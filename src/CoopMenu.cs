using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using HarmonyLib;
using Il2Cpp;
using UnityEngine;

namespace TLDCoop
{
    /// <summary>
    /// "ORTAK OYUN" in the game's own main menu and pause menu (Esc), drawn by the game's own menu (BasicMenu), so it
    /// looks like the rest of the game. Choosing it swaps the menu's items for ours, page by page:
    ///   CO-OP: status line, host / join (typed or copied address) / leave, PLAYERS, SETTINGS
    ///   PLAYERS: every player with role, status and where they are; a player's page; the host can remove a player (asked twice)
    ///   SETTINGS: PLAYER, VOICE AND KEYS, WORLD RULES, CONNECTION (each "NAME: VALUE", chosen = next value or a text box)
    /// Back (the BACK item, Esc, the pad's B) goes up one page, from the top back to the game's menu. Texts are typed in
    /// the game's rename window, opened up for addresses, names and passwords. The F keys keep working as shortcuts.
    /// </summary>
    internal static class CoopMenu
    {
        private const string EntryId = "TLDCoop";
        private const int EntryValue = 0x544C4443; // "TLDC"

        private sealed class Item
        {
            public readonly string Id, Label, Desc; public readonly Action Act; public readonly bool Selectable;
            public Item(string id, string label, string desc, Action act, bool selectable = true) { Id = id; Label = label ?? ""; Desc = desc ?? ""; Act = act; Selectable = selectable && act != null; }
        }

        // ---- what is shown now ----
        private static BasicMenu _menu;
        private static Action _back;
        private static bool _inSub;
        private static string _page = "root";
        private static int _chunk;
        private static string _selectId;
        private static string _shownKey = "";
        private static float _nextCheck, _nextSlowBuild;
        private static List<Item> _shown = new();
        private static bool _boxOpenedNow;

        // ---- a short note on one item (why a choice did nothing, what was copied), and the top line's flash ----
        private static string _noteId, _noteText; private static float _noteUntil;
        private static string _flash; private static float _flashUntil;

        // ---- for the state dump ----
        internal static int EntriesAdded, SubOpened, Actions, Builds;
        internal static string Last = "-", LastError = "-";
        private static int _capacity = -1;
        private static string _entryLabelShown; private static bool _entryLabelBroken;

        private static CoopMod Mod => CoopMod.Instance;

        // =====================================================================================
        // the entry in the game's menu
        // =====================================================================================

        /// <summary>Called after the game has built its main menu or pause menu: add our entry before the last one (Quit).</summary>
        internal static void AddEntry(BasicMenu m, Action reconfigure)
        {
            if (m == null) return;
            _inSub = false; _menu = m; _back = reconfigure; _page = "root";
            try
            {
                if (m.HasActiveItemByID(EntryId)) return;
                int n = m.GetItemCount();
                string label = EntryLabel();
                m.AddItem(EntryId, EntryValue, n, label, L.T("Arkadaşınla aynı dünyada oyna: sunucu aç ya da arkadaşına katıl.", "Play in the same world with your friend: host a server or join your friend."), null,
                    (Action)(() => Open(m, reconfigure)), Color.gray, Color.white);
                MoveBeforeLast(m);
                m.Refresh();
                _entryLabelShown = label;
                EntriesAdded++;
            }
            catch (Exception e) { Fail("adding the menu entry", e); }
        }

        /// <summary>"ORTAK OYUN", with how far a join is while one is under way ("ORTAK OYUN - %40").</summary>
        private static string EntryLabel()
        {
            string tag = ""; try { tag = Mod?.SessionTag() ?? ""; } catch { }
            return L.T("ORTAK OYUN", "CO-OP") + (tag.Length > 0 ? " - " + tag : "");
        }

        /// <summary>Put our entry just above the last item (Quit), and number the items again in their new order.</summary>
        private static void MoveBeforeLast(BasicMenu m)
        {
            try
            {
                var list = m.m_ItemModelList;
                if (list == null || list.Count < 3) return;
                int last = list.Count - 1;
                var ours = list[last];
                if (ours == null || ours.m_Id != EntryId) return;
                list.RemoveAt(last);
                list.Insert(last - 1, ours);
                for (int i = 0; i < list.Count; i++) if (list[i] != null) list[i].m_ItemIndex = i;
            }
            catch (Exception e) { Fail("moving the entry above Quit", e); }
        }

        /// <summary>The game's menu is up (not ours): keep the entry's label telling how far a join is.</summary>
        private static void UpdateEntryLabel()
        {
            if (_entryLabelBroken || _menu == null) return;
            string want = EntryLabel();
            if (want == _entryLabelShown) return;
            try
            {
                var list = _menu.m_ItemModelList;
                if (list == null) return;
                for (int i = 0; i < list.Count; i++)
                {
                    var it = list[i];
                    if (it == null || it.m_Id != EntryId) continue;
                    if (it.m_LabelText != want) { it.m_LabelText = want; _menu.Refresh(); }
                    _entryLabelShown = want;
                    return;
                }
            }
            catch (Exception e) { _entryLabelBroken = true; Fail("updating the CO-OP entry's label (stopped)", e); }
        }

        // =====================================================================================
        // pages
        // =====================================================================================

        private static void Open(BasicMenu m, Action reconfigure)
        {
            _menu = m; _back = reconfigure;
            SubOpened++;
            Go("root");
            Build();
        }

        private static void Go(string page, string select = null) { _page = page; _chunk = 0; _selectId = select; }

        /// <summary>Our items for the page shown now. Rebuilt after every choice and when what they show changes.</summary>
        private static void Build()
        {
            var m = _menu; var mod = Mod;
            if (m == null || mod == null) return;
            try
            {
                var items = Compose(mod);
                Render(m, items);
                _shownKey = KeyOf(items);
                _inSub = true;
                Builds++;
            }
            catch (Exception e)
            {
                Fail("building the menu page " + _page, e);
                // never leave the player in a broken page: back to the game's own menu
                _inSub = false; _page = "root";
                try { _back?.Invoke(); } catch { }
            }
        }

        internal static void Rebuild() { if (_inSub) Build(); }

        private static List<Item> Compose(CoopMod mod)
        {
            var list = new List<Item>();
            var net = mod.Net;
            // a page about players makes no sense once co-op is off
            if (net.Mode == NetMode.Off && (_page == "players" || _page.StartsWith("player:") || _page.StartsWith("kick:"))) Go("root");
            if (_page == "settings") ComposeSettingsRoot(list, mod);
            else if (_page.StartsWith("settings/")) ComposeSettingsPage(list, mod, _page.Substring(9));
            else if (_page == "players") ComposePlayers(list, mod);
            else if (_page.StartsWith("player:") && byte.TryParse(_page.Substring(7), out var pid)) ComposePlayer(list, mod, pid);
            else if (_page.StartsWith("kick:") && byte.TryParse(_page.Substring(5), out var kid)) ComposeKick(list, mod, kid);
            else { _page = "root"; ComposeRoot(list, mod); }
            return list;
        }

        private static Item Header(string line, string desc) => new Item("status", Flash() ?? line, desc, null, false);
        private static Item BackItem() => new Item("back", L.T("GERİ", "BACK"), L.T("Önceki menüye dön.", "Back to the previous menu."), Back);

        private static void ComposeRoot(List<Item> list, CoopMod mod)
        {
            var net = mod.Net;
            var (_, line, help) = mod.SessionState();
            list.Add(Header(line, help));
            if (net.Mode == NetMode.Off)
            {
                list.Add(new Item("host", L.T("SUNUCU AÇ", "HOST"), WorldSync.InGame()
                    ? L.T("Bu dünyayı arkadaşınla paylaş. Sonra adresini kopyalayıp arkadaşına gönder.", "Share this world with your friend. Then copy your address and send it to them.")
                    : L.T("Sunucuyu aç, sonra kendi kaydını yükle. Arkadaşın bağlanınca dünyan ona gönderilir.", "Open the server, then load your own save. When your friend connects, your world is sent to them."),
                    () => { mod.Host(); Done("server opened"); }));
                string addr = mod.JoinAddress;
                string clip = CoopMod.ClipboardAddress();
                if (clip != null && clip != addr)
                    list.Add(new Item("joinclip", L.T("KATIL (PANODAKİ): ", "JOIN (COPIED): ") + clip, L.T("Arkadaşının gönderdiği, kopyaladığın adrese bağlan.", "Connect to the address your friend sent you and you copied."),
                        () => { mod.JoinFromMenu(clip); Done("joining the copied address"); }));
                list.Add(new Item("join", L.T("KATIL: ", "JOIN: ") + addr, L.T("Arkadaşının sunucusuna bu adresle bağlan.", "Connect to your friend's server at this address."),
                    () => { mod.JoinFromMenu(addr); Done("joining"); }));
                list.Add(new Item("type", L.T("ADRESİ YAZ", "TYPE ADDRESS"), L.T("Arkadaşının adresini yaz (ör. 203.0.113.5 ya da isim.duckdns.org); Ctrl+V kopyalanmış adresi yapıştırır.", "Type your friend's address (e.g. 203.0.113.5 or name.duckdns.org); Ctrl+V pastes a copied one."), AskAddress));
                if (net.LastFail == JoinFail.Password)
                    list.Add(new Item("joinpw", L.T("ŞİFREYİ YAZ VE KATIL", "TYPE THE PASSWORD AND JOIN"), L.T("Bu sunucu şifreli: sunucu sahibinin verdiği şifreyi yaz, ardından yeniden katılınır.", "This server has a password: type the one the host gave you and the join is tried again."),
                        () => AskJoinPassword(true, mod.HasJoinPassword)));
            }
            else if (net.Mode == NetMode.Host)
            {
                string lan = CoopMod.LanAddress(), pub = PortOpener.PublicAddress;
                if (pub != null)
                    list.Add(new Item("copypub", L.T("İNTERNET: ", "INTERNET: ") + pub, PortOpener.Opened
                        ? L.T("Seçince kopyalanır. Başka evdeki arkadaşına gönder; o KATIL (PANODAKİ) seçer.", "Choose to copy it. Send it to a friend in another home; they choose JOIN (COPIED).")
                        : L.T("Seçince kopyalanır. Başka evdeki arkadaşına gönder. Modemde UDP " + mod.Port + " bu bilgisayara yönlendirilmiş olmalı.", "Choose to copy it. Send it to a friend in another home. Your router must forward UDP " + mod.Port + " to this PC."),
                        () => Copy("copypub", pub, true)));
                if (lan != null)
                    list.Add(new Item("copylan", L.T("EV AĞI: ", "HOME NETWORK: ") + lan, L.T("Seçince kopyalanır. Aynı evdeki (aynı modeme bağlı) arkadaşına gönder.", "Choose to copy it. Send it to a friend in the same home (on the same router)."),
                        () => Copy("copylan", lan, true)));
                list.Add(PlayersItem(mod));
                list.Add(new Item("stop", L.T("SUNUCUYU KAPAT", "STOP SERVER"), L.T("Ortak oyunu bitir; arkadaşların bağlantısı kesilir.", "End co-op; your friends are disconnected."),
                    () => { mod.Disconnect(); Done("server stopped"); }));
            }
            else
            {
                if (net.IsConnected)
                {
                    list.Add(PlayersItem(mod));
                    list.Add(new Item("leave", L.T("AYRIL", "LEAVE"), L.T("Arkadaşının dünyasından ayrıl.", "Leave your friend's world."), () => { mod.Disconnect(); Done("left"); }));
                }
                else
                    list.Add(new Item("leave", L.T("KATILMAKTAN VAZGEÇ", "CANCEL JOINING"), L.T("Bağlanmayı durdur.", "Stop connecting."), () => { mod.Disconnect(); Done("join cancelled"); }));
            }
            list.Add(new Item("settings", L.T("AYARLAR", "SETTINGS"), L.T("Adın, dil, sesli konuşma, tuşlar, dünya kuralları, şifre ve bağlantı.", "Your name, language, voice chat, keys, world rules, password and connection."), () => Go("settings")));
            list.Add(BackItem());
        }

        private static Item PlayersItem(CoopMod mod)
        {
            int n = 1 + mod.WelcomedCount();
            return new Item("players", L.T($"OYUNCULAR ({n})", $"PLAYERS ({n})"), mod.Net.Mode == NetMode.Host
                ? L.T("Kim nerede, ne yapıyor, gecikmesi ne; buradan bir oyuncuyu oyundan çıkarabilirsin.", "Who is where, what they are doing and their latency; you can remove a player here.")
                : L.T("Kim nerede, ne yapıyor, gecikmesi ne.", "Who is where, what they are doing and their latency."), () => Go("players"));
        }

        private static readonly string[] SettingPages = { "player", "voice", "rules", "sharing", "connection" };
        private static string PageTitle(string p) => p switch
        {
            "player" => L.T("OYUNCU", "PLAYER"),
            "voice" => L.T("SES VE TUŞLAR", "VOICE AND KEYS"),
            "rules" => L.T("DÜNYA KURALLARI", "WORLD RULES"),
            "sharing" => L.T("PAYLAŞIM", "SHARING"),
            _ => L.T("BAĞLANTI", "CONNECTION"),
        };
        private static string PageHelp(string p) => p switch
        {
            "player" => L.T("Adın, modun dili ve arkadaşının nasıl görüneceği.", "Your name, the mod's language and how your friend looks."),
            "voice" => L.T("Sesli konuşma, menzili; konuşma, ıslık ve verme tuşları.", "Voice chat and its range; the talk, whistle and give keys."),
            "rules" => L.T("Herkes için aynı olması gereken kurallar: sunucu sahibi belirler, katılanlar onunkini kullanır.", "Rules that must be the same for everybody: the host decides, whoever joins uses the host's."),
            "sharing" => L.T("Neyin arkadaşlarla paylaşıldığı: dünya etkileşimleri, kutup ışıkları, dünya durumları, tren. Sorun çıkaranı buradan kapat.", "What is shared with friends: world interactions, the aurora, world states, the train. Switch off whatever causes trouble."),
            _ => L.T("Sunucu şifresi, oyuncu sayısı, port ve katılma şifresi.", "Server password, player limit, port and join password."),
        };

        private static void ComposeSettingsRoot(List<Item> list, CoopMod mod)
        {
            list.Add(Header(L.T("AYARLAR", "SETTINGS") + (mod.FollowingHost ? L.T(" - SUNUCUNUN KURALLARI GEÇERLİ", " - THE HOST'S RULES APPLY") : ""),
                L.T("Bir bölüm seç. Değişiklikler hemen kaydedilir.", "Choose a section. Changes are saved at once.")));
            foreach (var p in SettingPages)
            {
                string page = p;
                list.Add(new Item("page_" + page, PageTitle(page), PageHelp(page), () => Go("settings/" + page)));
            }
            list.Add(new Item("feedback", L.T("GERİ BİLDİRİM", "FEEDBACK"), L.T("Hata ve önerilerin için: " + L.FeedbackMail + " (seçince adres kopyalanır).", "Bugs and ideas: " + L.FeedbackMail + " (choose to copy the address)."),
                () => Copy("feedback", L.FeedbackMail, false)));
            list.Add(new Item("support", L.T("MODU DESTEKLE", "SUPPORT THE MOD"), L.T("Modun sayfasını tarayıcıda açar: indirme, eksikler ve isteğe bağlı bağış. Mod her zaman ücretsiz.", "Opens the mod's page in your browser: downloads, known issues and optional donations. The mod is always free."), OpenPage));
            list.Add(BackItem());
        }

        private static void ComposeSettingsPage(List<Item> list, CoopMod mod, string page)
        {
            if (Array.IndexOf(SettingPages, page) < 0) { Go("settings"); ComposeSettingsRoot(list, mod); return; }
            list.Add(Header(L.T("AYARLAR > ", "SETTINGS > ") + PageTitle(page), PageHelp(page)));
            foreach (var s in mod.MenuSettings)
            {
                if (s.Page != page) continue;
                var set = s;
                string id = "set_" + set.Id;
                string desc = mod.SettingDescription(set);
                string why = mod.WhyLocked(set);
                if (why != null) desc = why + " " + desc;
                list.Add(new Item(id, mod.SettingLabel(set), Note(id, desc), () => ChooseSetting(mod, set)));
            }
            list.Add(BackItem());
        }

        private static void ChooseSetting(CoopMod mod, CoopSetting s)
        {
            string id = "set_" + s.Id;
            string why = mod.WhyLocked(s);
            if (why != null) { SetNote(id, why); Done(s.Id + ": locked"); return; }
            if (s.Typed) { AskSetting(mod, s); return; }
            string err = mod.ChangeSetting(s, null);
            if (err != null) SetNote(id, err);
            Done(s.Id + (err == null ? ": changed" : ": refused"));
        }

        private static void ComposePlayers(List<Item> list, CoopMod mod)
        {
            var rows = mod.PlayerRows();
            int n = 0; foreach (var r in rows) if (!r.Away) n++;
            list.Add(Header(L.T($"OYUNCULAR ({n})", $"PLAYERS ({n})"), mod.Net.Mode == NetMode.Host
                ? L.T("Bir arkadaşını seçince ayrıntıları ve oyundan çıkarma seçeneği açılır.", "Choose a friend for details and the option to remove them from the game.")
                : L.T("Bir oyuncuyu seçince ayrıntıları açılır.", "Choose a player for details.")));
            foreach (var r in rows)
            {
                byte id = r.Id;
                bool canOpen = !r.Self && !r.Away;
                list.Add(new Item(r.Away ? "away_" + r.Name : "player_" + id, CoopMod.PlayerLabel(r), mod.PlayerDetail(r), canOpen ? (Action)(() => Go("player:" + id)) : null));
            }
            list.Add(BackItem());
        }

        private static PlayerRow FindRow(CoopMod mod, byte id)
        {
            foreach (var r in mod.PlayerRows()) if (r.Id == id && !r.Self && !r.Away) return r;
            return null;
        }

        private static void ComposePlayer(List<Item> list, CoopMod mod, byte id)
        {
            var r = FindRow(mod, id);
            if (r == null) { Go("players"); SetFlash(L.T("BU OYUNCU ARTIK BAĞLI DEĞİL", "THAT PLAYER IS NO LONGER CONNECTED")); ComposePlayers(list, mod); return; }
            string detail = mod.PlayerDetail(r);
            list.Add(Header(r.Name + " (" + CoopMod.RoleText(r) + ")", detail));
            list.Add(new Item("p_status", L.T("DURUM: ", "STATUS: ") + r.Status, detail, null, false));
            string where = CoopMod.WhereText(r);
            if (!r.SameRegion && r.Known) where = r.Region;
            else if (r.SameRegion && r.Known && r.Distance >= 0f) where = r.Region + " - " + Mathf.RoundToInt(r.Distance) + " m";
            list.Add(new Item("p_where", L.T("YER: ", "WHERE: ") + (where.Length > 0 ? where : L.T("HENÜZ DÜNYADA DEĞİL", "NOT IN THE WORLD YET")), detail, null, false));
            list.Add(new Item("p_ping", L.T("GECİKME: ", "LATENCY: ") + (r.Ping >= 0 ? r.Ping + " ms" : L.T("ÖLÇÜLÜYOR", "BEING MEASURED")), detail, null, false));
            if (r.Vitals.Length > 0) list.Add(new Item("p_vitals", L.T("SAĞLIK: ", "HEALTH: ") + r.Vitals, detail, null, false));
            if (mod.Net.Mode == NetMode.Host && !r.Host)
                list.Add(new Item("kick_ask", L.T("OYUNDAN ÇIKAR", "REMOVE FROM GAME"), L.T($"{r.Name} oyundan çıkarılır; önce bir kez daha sorulur.", $"{r.Name} is removed from the game; you are asked once more first."),
                    () => Go("kick:" + id, "kick_no")));
            list.Add(BackItem());
        }

        private static void ComposeKick(List<Item> list, CoopMod mod, byte id)
        {
            var r = mod.Net.Mode == NetMode.Host ? FindRow(mod, id) : null;
            if (r == null) { Go("players"); ComposePlayers(list, mod); return; }
            string name = r.Name;
            list.Add(Header(L.T($"{name} OYUNDAN ÇIKARILSIN MI?", $"REMOVE {name} FROM THE GAME?"),
                L.T($"{name} oyundan çıkarılır ve bunu bir mesajla öğrenir; iki dakika boyunca tekrar katılamaz. Dünyada yaptıkları kalır.", $"{name} is disconnected and told so in a message; they cannot join again for two minutes. What they did in the world stays.")));
            list.Add(new Item("kick_no", L.T("HAYIR, KALSIN", "NO, LET THEM STAY"), L.T("Vazgeç ve geri dön.", "Never mind, go back."), () => Go("player:" + id, "kick_ask")));
            list.Add(new Item("kick_yes", L.T("EVET, ÇIKAR", "YES, REMOVE"), Note("kick_yes", L.T($"{name} şimdi oyundan çıkarılır.", $"{name} is removed from the game now.")), () =>
            {
                string err = mod.KickPlayer(id);
                if (err != null) { SetNote("kick_yes", err); Done("kick failed: " + err); return; }
                Go("players");
                SetFlash(L.T($"{name} OYUNDAN ÇIKARILDI", $"{name} WAS REMOVED"));
                Done("kicked player " + id);
            }));
            list.Add(BackItem());
        }

        // =====================================================================================
        // drawing a page into the game's menu
        // =====================================================================================

        /// <summary>How many items the game's menu shows; a longer page is cut into parts with a MORE item (only if it cannot scroll).</summary>
        private static int Capacity(BasicMenu m)
        {
            int cap = 99;
            try
            {
                int max = BasicMenu.m_MaxMenuItems; // (one limit for every menu of the game)
                if (!m.m_CanScroll && max > 0) cap = Math.Max(7, max);
            }
            catch { cap = 99; }
            _capacity = cap;
            return cap;
        }

        private static void Render(BasicMenu m, List<Item> items)
        {
            var shown = items;
            int cap = Capacity(m);
            if (items.Count > cap && items.Count >= 3)
            {
                // header, a part of the body, MORE, BACK
                var head = items[0]; var back = items[items.Count - 1];
                var body = items.GetRange(1, items.Count - 2);
                int per = Math.Max(1, cap - 3);
                int parts = (body.Count + per - 1) / per;
                _chunk = ((_chunk % parts) + parts) % parts;
                shown = new List<Item> { head };
                shown.AddRange(body.GetRange(_chunk * per, Math.Min(per, body.Count - _chunk * per)));
                int part = _chunk + 1;
                shown.Add(new Item("more", L.T($"DAHA FAZLASI ({part}/{parts})", $"MORE ({part}/{parts})"), L.T("Bu bölümün diğer seçenekleri.", "The other choices of this section."),
                    () => { _chunk++; _selectId = "more"; }));
                shown.Add(back);
            }
            else _chunk = 0;

            m.Reset();
            for (int i = 0; i < shown.Count; i++)
            {
                var it = shown[i];
                m.AddItem(EntryId + "_" + it.Id, EntryValue + 1 + i, i, it.Label, it.Desc, null, (Action)(() => Run(it)), Color.gray, Color.white);
                if (!it.Selectable) { try { m.SetItemSelectable(i, false); } catch { } }
            }
            try { m.SetBackAction((Action)BackAction); } catch { }
            m.Refresh();
            int sel = -1;
            for (int i = 0; i < shown.Count; i++) if (shown[i].Selectable && shown[i].Id == _selectId) { sel = i; break; }
            if (sel < 0) for (int i = 0; i < shown.Count; i++) if (shown[i].Selectable) { sel = i; break; }
            if (sel >= 0) { try { m.SetItemSelected(sel); } catch { } }
            _shown = shown;
        }

        private static string KeyOf(List<Item> items)
        {
            var sb = new System.Text.StringBuilder(_page).Append('|').Append(_chunk);
            foreach (var it in items) sb.Append('\n').Append(it.Id).Append('=').Append(it.Label).Append('|').Append(it.Desc).Append(it.Selectable ? "" : "|x");
            return sb.ToString();
        }

        private static void Run(Item it)
        {
            Actions++;
            _inSub = true; // one of our items was chosen: our page is the one shown
            _selectId = it.Id;
            _boxOpenedNow = false;
            try { it.Act?.Invoke(); }
            catch (Exception e) { Fail("menu item " + it.Id, e); }
            // a text box just opened over the menu: drawing the menu again now could take the keyboard away from it
            if (_inSub && !_boxOpenedNow) Build();
        }

        private static void Done(string what) { Last = what; CoopMod.Log("Menu: " + what); }

        /// <summary>One page up; from the top, back to the game's own menu. (The BACK item: the page is drawn after it.)</summary>
        private static void Back()
        {
            string p = _page;
            if (p == "root")
            {
                _inSub = false;
                try { _back?.Invoke(); }
                catch (Exception e) { Fail("going back", e); }
                return;
            }
            if (p.StartsWith("settings/")) Go("settings", "page_" + p.Substring(9));
            else if (p == "settings") Go("root", "settings");
            else if (p == "players") Go("root", "players");
            else if (p.StartsWith("player:")) Go("players", "player_" + p.Substring(7));
            else if (p.StartsWith("kick:")) Go("player:" + p.Substring(5), "kick_ask");
            else Go("root");
        }

        /// <summary>Esc or the pad's back button.</summary>
        private static void BackAction()
        {
            Actions++;
            Back();
            if (_inSub) Build();
        }

        private static string Flash() => _flash != null && Time.realtimeSinceStartup < _flashUntil ? L.Pick(_flash) : null;
        private static void SetFlash(string text) { _flash = text; _flashUntil = Time.realtimeSinceStartup + 4f; }
        private static string Note(string id, string desc) => _noteId == id && Time.realtimeSinceStartup < _noteUntil ? _noteText + " " + desc : desc;
        private static void SetNote(string id, string text) { _noteId = id; _noteText = text; _noteUntil = Time.realtimeSinceStartup + 6f; }

        /// <summary>Every frame: text boxes, a password asked for, and our page kept current.</summary>
        internal static void Update()
        {
            float now = Time.realtimeSinceStartup;
            BoxUpdate(now);
            if (_askPwAt > 0f && now >= _askPwAt) { _askPwAt = -1f; AskPasswordNow(); }
            if (now < _nextCheck) return;
            _nextCheck = now + 0.5f;
            try
            {
                if (_menu == null) return;
                bool active = false;
                try { active = _menu.gameObject.activeInHierarchy; } catch { active = false; }
                if (!active) return; // hidden for now (a panel on top, the pause menu closed): look again later
                if (_box != BoxKind.None || ConfirmationUp()) return; // never redraw under a message or a text box
                _inSub = ShowsOurPage(_menu); // the game may have put its own items back meanwhile
                if (!_inSub) { UpdateEntryLabel(); return; }
                var mod = Mod; if (mod == null) return;
                var items = Compose(mod);
                string key = KeyOf(items);
                if (key == _shownKey) return;
                // a page of players changes with every step a friend takes: at most every 1.5 s
                bool slow = _page == "players" || _page.StartsWith("player:");
                if (slow && now < _nextSlowBuild) return;
                if (slow) _nextSlowBuild = now + 1.5f;
                // keep the item the player has moved to, not the one chosen last
                try { string cur = _menu.GetSelectedItemId(); if (!string.IsNullOrEmpty(cur) && cur.StartsWith(EntryId + "_")) _selectId = cur.Substring(EntryId.Length + 1); } catch { }
                Render(_menu, items);
                _shownKey = key;
                Builds++;
            }
            catch (Exception e) { Fail("keeping the menu current", e); _inSub = false; }
        }

        /// <summary>The game's menu holds one of our pages (its first item is our status line).</summary>
        private static bool ShowsOurPage(BasicMenu m)
        {
            try { var list = m.m_ItemModelList; return list != null && list.Count > 0 && list[0] != null && (list[0].m_Id ?? "").StartsWith(EntryId + "_"); }
            catch { return false; }
        }

        /// <summary>A message or text box of the game is on screen (our page is not drawn again under it).</summary>
        private static bool ConfirmationUp()
        {
            try
            {
                var conf = InterfaceManager.GetPanel<Panel_Confirmation>();
                if (conf == null || !conf.isActiveAndEnabled) return false;
                try { return conf.GetCurrentConfirmationRequest() != null; } catch { return false; } // unknown: better a redraw than a frozen page
            }
            catch { return false; }
        }

        // =====================================================================================
        // text boxes (the game's rename window)
        // =====================================================================================

        private enum BoxKind { None, Address, Name, Password, Port }
        private static BoxKind _box;
        private static bool _boxSecret, _boxBlank, _renameSeen; private static int _boxMax = 64;
        private static float _boxFixUntil = -1f, _boxOpenedAt;
        private static bool _vWasDown;
        internal static int BoxesShown, Pastes;
        // what the game's own text box had before ours changed it (it is the one the game uses to name saves)
        private static bool _origSaved; private static UIInput.Validation _origValidation; private static int _origLimit;
        private static UIInput.InputType _origType; private static uint _origMax; private static bool _origBlank;
        private static TextInputField _boxField;

        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);

        /// <summary>Show the game's text box; done(text) runs when the player confirms. False when no box can be shown.</summary>
        private static bool AskText(BoxKind kind, string title, string current, int maxLen, bool secret, bool allowBlank, Action<string> done)
        {
            Panel_Confirmation conf = null;
            try { conf = InterfaceManager.GetPanel<Panel_Confirmation>(); } catch { }
            if (conf == null) { Last = "no confirmation panel"; return false; }
            RestoreInput(); // an older box of ours that was never seen to close
            _box = kind; _boxSecret = secret; _boxBlank = allowBlank; _boxMax = Math.Max(1, maxLen);
            try
            {
                conf.ShowRenamePanel(title, current ?? "", L.T("TAMAM", "OK"), L.T("İPTAL", "CANCEL"), (Action)(() => BoxConfirmed(conf, kind, done)), null);
            }
            catch (Exception e) { _box = BoxKind.None; Fail("showing the text box", e); return false; }
            // the window may wait behind a message of the game: keep trying to open it up until it is on screen
            _boxOpenedAt = Time.realtimeSinceStartup; _boxFixUntil = _boxOpenedAt + 60f; _renameSeen = false;
            _vWasDown = true; _boxOpenedNow = true; BoxesShown++;
            Last = kind + " box shown";
            return true;
        }

        private static void BoxConfirmed(Panel_Confirmation conf, BoxKind kind, Action<string> done)
        {
            string t = null;
            try { t = conf.GetInputFieldText(); } catch { }
            RestoreInput();
            _box = BoxKind.None;
            try { done?.Invoke(t ?? ""); } catch (Exception e) { Fail("the text box (" + kind + ")", e); }
            // (no redraw from inside the window's own callback: Update draws the page again once the window is gone)
        }

        private static void BoxUpdate(float now)
        {
            if (_box == BoxKind.None) return;
            if (_boxFixUntil > 0f) FixInput(now);
            PasteKey();
            if (now < _boxOpenedAt + 0.5f) return;
            // closed without OK (cancel, Esc): give the game its text box back as it was. The rename request is the sure
            // sign; the visible input field only counts while that sign has not been seen working for this box.
            bool rename = false, renameKnown = false, field = false;
            Panel_Confirmation conf = null;
            try { conf = InterfaceManager.GetPanel<Panel_Confirmation>(); } catch { }
            if (conf != null)
            {
                try { rename = conf.IsConfirmationEnabled(Panel_Confirmation.ConfirmationType.Rename); renameKnown = true; } catch { }
                try { field = conf.isActiveAndEnabled && conf.m_CurrentGroup?.m_InputField != null; } catch { }
            }
            if (rename) _renameSeen = true;
            bool open = rename || (field && !(_renameSeen && renameKnown));
            if (open) return;
            RestoreInput();
            _box = BoxKind.None;
            Last = "text box closed";
        }

        /// <summary>The rename window is made for save names: let it take addresses, names and passwords (hidden), and longer text.</summary>
        private static void FixInput(float now)
        {
            if (now > _boxFixUntil) { _boxFixUntil = -1f; return; }
            try
            {
                var conf = InterfaceManager.GetPanel<Panel_Confirmation>();
                if (conf == null || !conf.isActiveAndEnabled) return;
                bool ours = true;
                try { ours = conf.IsConfirmationEnabled(Panel_Confirmation.ConfirmationType.Rename); } catch { }
                if (!ours) return; // another message of the game is shown first
                var field = conf.m_CurrentGroup?.m_InputField;
                if (field == null) return;
                var input = field.m_Input;
                if (!_origSaved)
                {
                    _origMax = field.m_MaxLength; _origBlank = field.m_AllowBlankText;
                    if (input != null) { _origValidation = input.validation; _origLimit = input.characterLimit; _origType = input.inputType; }
                    _origSaved = true;
                }
                field.SetMaxLength((uint)_boxMax);
                field.m_AllowBlankText = _boxBlank;
                if (input != null)
                {
                    input.validation = UIInput.Validation.None;
                    input.characterLimit = _boxMax;
                    input.inputType = _boxSecret ? UIInput.InputType.Password : UIInput.InputType.Standard;
                }
                _boxField = field;
                _boxFixUntil = -1f;
            }
            catch (Exception e) { _boxFixUntil = -1f; Fail("opening the text box up", e); }
        }

        private static void RestoreInput()
        {
            if (!_origSaved || _boxField == null) { _boxFixUntil = -1f; return; }
            try
            {
                var field = _boxField;
                field.SetMaxLength(_origMax);
                field.m_AllowBlankText = _origBlank;
                var input = field.m_Input;
                if (input != null) { input.validation = _origValidation; input.characterLimit = _origLimit; input.inputType = _origType; }
            }
            catch (Exception e) { Fail("giving the text box back", e); }
            _boxField = null; _boxFixUntil = -1f;
        }

        /// <summary>The game's text box has no paste: Ctrl+V puts the clipboard in while one of our boxes is up.</summary>
        private static void PasteKey()
        {
            try
            {
                bool v = (GetAsyncKeyState(0x56) & 0x8000) != 0, ctrl = (GetAsyncKeyState(0x11) & 0x8000) != 0;
                if (v && ctrl && !_vWasDown && Application.isFocused) Paste();
                _vWasDown = v;
            }
            catch { }
        }

        /// <summary>Put the clipboard into our open text box (an address box only takes an address). Returns false if nothing went in.</summary>
        private static bool Paste()
        {
            if (_box == BoxKind.None) return false;
            try
            {
                var conf = InterfaceManager.GetPanel<Panel_Confirmation>();
                var field = conf != null && conf.isActiveAndEnabled ? conf.m_CurrentGroup?.m_InputField : null;
                if (field == null) return false;
                string text = _box == BoxKind.Address ? CoopMod.ClipboardAddress() : ClipboardLine(_boxMax);
                if (string.IsNullOrEmpty(text)) return false;
                field.SetText(text);
                try { if (field.m_Input != null) field.m_Input.value = text; } catch { }
                Pastes++;
                Last = "pasted into the " + _box + " box"; // (never the text: it may be a password)
                return true;
            }
            catch (Exception e) { Fail("pasting", e); return false; }
        }

        private static void AskAddress()
        {
            var mod = Mod;
            AskText(BoxKind.Address, L.T("ARKADAŞININ ADRESİ (Ctrl+V yapıştırır)", "YOUR FRIEND'S ADDRESS (Ctrl+V pastes)"), CoopMod.ClipboardAddress() ?? mod.JoinAddress, 64, false, false, t =>
            {
                t = (t ?? "").Trim();
                string ok = CoopMod.LooksLikeAddress(t);
                if (ok == null) { SetNote("type", L.T("Bu bir adres gibi görünmüyor: ", "That does not look like an address: ") + t); CoopMod.Hud(L.T("Bu bir adres gibi görünmüyor: ", "That does not look like an address: ") + t); Last = "typed address refused"; return; }
                mod.SetJoinAddress(ok);
                Done("join address typed: " + ok);
            });
        }

        private static void AskSetting(CoopMod mod, CoopSetting s)
        {
            string id = "set_" + s.Id;
            string title, current = "";
            BoxKind kind;
            switch (s.Id)
            {
                case "name": kind = BoxKind.Name; title = L.T("ADIN (arkadaşların bunu görür)", "YOUR NAME (your friends see it)"); current = mod.PlayerName; break;
                case "password": kind = BoxKind.Password; title = L.T("SUNUCU ŞİFRESİ (boş = şifre yok)", "SERVER PASSWORD (empty = none)"); current = mod.ServerPasswordText; break;
                case "joinpassword": kind = BoxKind.Password; title = L.T("KATILMA ŞİFRESİ (boş = yok)", "JOIN PASSWORD (empty = none)"); break;
                case "port": kind = BoxKind.Port; title = L.T("PORT (1024-65535)", "PORT (1024-65535)"); current = mod.Port.ToString(); break;
                default: kind = BoxKind.Name; title = s.Name; try { current = s.Raw(); } catch { } break;
            }
            bool shown = AskText(kind, title, current, s.MaxLength, s.Secret, s.AllowBlank, t =>
            {
                string err = mod.ChangeSetting(s, t ?? "");
                if (err != null) SetNote(id, err);
                Done(s.Id + (err == null ? ": typed" : ": refused"));
            });
            if (!shown) SetNote(id, L.T("Yazı kutusu açılamadı.", "The text box could not be opened."));
        }

        // ---- the server wants a password ----
        private static float _askPwAt = -1f; private static bool _askPwWrong;

        /// <summary>A join was refused for its password: ask for it next frame where a text box can be shown. False if it cannot be shown here.</summary>
        internal static bool AskJoinPasswordSoon(bool hadOne)
        {
            bool menuUp = false;
            try { menuUp = _menu != null && _menu.gameObject.activeInHierarchy; } catch { }
            if (WorldSync.InGame() && !menuUp) return false; // playing: no box over the game, the HUD says what to do
            _askPwAt = Time.realtimeSinceStartup + 0.3f; _askPwWrong = hadOne;
            return true;
        }

        private static void AskPasswordNow()
        {
            var mod = Mod;
            if (mod == null || mod.Net.Mode != NetMode.Off || mod.Net.LastFail != JoinFail.Password) return;
            if (!AskJoinPassword(true, _askPwWrong))
                CoopMod.Popup(L.T("ORTAK DÜNYA", "SHARED WORLD"), mod.Net.LastFailText + " " + L.T("ORTAK OYUN > ŞİFREYİ YAZ VE KATIL ile yaz.", "Type it under CO-OP > TYPE THE PASSWORD AND JOIN."));
        }

        /// <summary>Ask for the join password; with retry, join the same server again once it is typed.</summary>
        private static bool AskJoinPassword(bool retry, bool wrong)
        {
            var mod = Mod;
            string title = wrong ? L.T("ŞİFRE YANLIŞ: TEKRAR YAZ", "WRONG PASSWORD: TYPE IT AGAIN") : L.T("BU SUNUCU ŞİFRELİ: ŞİFREYİ YAZ", "THIS SERVER HAS A PASSWORD: TYPE IT");
            return AskText(BoxKind.Password, title, "", 32, true, false, t =>
            {
                t = (t ?? "").Trim();
                if (t.Length == 0) return;
                mod.SetJoinPassword(t);
                if (!retry) return;
                string addr = mod.RetryAddress();
                Done("joining again with the typed password");
                mod.JoinFromMenu(addr);
            });
        }

        // =====================================================================================
        // clipboard
        // =====================================================================================
        [DllImport("user32.dll")] private static extern bool OpenClipboard(IntPtr owner);
        [DllImport("user32.dll")] private static extern bool CloseClipboard();
        [DllImport("user32.dll")] private static extern bool EmptyClipboard();
        [DllImport("user32.dll")] private static extern IntPtr SetClipboardData(uint format, IntPtr mem);
        [DllImport("user32.dll")] private static extern IntPtr GetClipboardData(uint format);
        [DllImport("kernel32.dll")] private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
        [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr h);
        [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr h);

        internal static bool SetClipboard(string text)
        {
            try
            {
                if (!OpenClipboard(IntPtr.Zero)) return false;
                try
                {
                    EmptyClipboard();
                    var bytes = (text.Length + 1) * 2;
                    var h = GlobalAlloc(0x0002 /* GMEM_MOVEABLE */, (UIntPtr)bytes);
                    if (h == IntPtr.Zero) return false;
                    var p = GlobalLock(h);
                    if (p == IntPtr.Zero) return false; // (0.15 review) a copy to address 0 is an access violation: it would take the game down
                    var chars = (text + "\0").ToCharArray();
                    Marshal.Copy(chars, 0, p, chars.Length);
                    GlobalUnlock(h);
                    return SetClipboardData(13 /* CF_UNICODETEXT */, h) != IntPtr.Zero;
                }
                finally { CloseClipboard(); }
            }
            catch { return false; }
        }

        /// <summary>The first line of the clipboard's text, trimmed and cut to max characters (null if there is none).</summary>
        private static string ClipboardLine(int max)
        {
            string text = null;
            try
            {
                if (!OpenClipboard(IntPtr.Zero)) return null;
                try
                {
                    var h = GetClipboardData(13); // CF_UNICODETEXT
                    if (h == IntPtr.Zero) return null;
                    var p = GlobalLock(h);
                    if (p == IntPtr.Zero) return null;
                    try { text = Marshal.PtrToStringUni(p); } finally { GlobalUnlock(h); }
                }
                finally { CloseClipboard(); }
            }
            catch { return null; }
            if (text == null) return null;
            int nl = text.IndexOfAny(new[] { '\r', '\n' });
            if (nl >= 0) text = text.Substring(0, nl);
            text = text.Trim();
            if (text.Length > max) text = text.Substring(0, max);
            return text.Length > 0 ? text : null;
        }

        private static void Copy(string id, string text, bool forFriend)
        {
            bool ok = SetClipboard(text);
            SetFlash(ok ? L.Both("KOPYALANDI: " + text, "COPIED: " + text) : L.Both("KOPYALANAMADI", "COULD NOT COPY"));
            if (forFriend) CoopMod.Hud(ok ? L.T($"Kopyalandı: {text}. Mesajla arkadaşına gönder.", $"Copied: {text}. Send it to your friend in a message.") : L.T("Kopyalanamadı: adresi elle yaz: ", "Could not copy it, type it yourself: ") + text);
            else CoopMod.Hud(ok ? L.T($"Kopyalandı: {text}. Hata ve önerilerini bu adrese yaz, teşekkürler!", $"Copied: {text}. Send bugs and ideas there, thank you!") : text);
            Done(ok ? "copied " + text : "copy failed");
        }

        /// <summary>The mod's page (downloads, known issues, optional donations) in the player's browser.</summary>
        private static void OpenPage()
        {
            try { Application.OpenURL(L.ProjectPage); Done("page opened"); }
            catch (Exception e) { Fail("opening the page", e); }
            SetFlash(L.Both("SAYFA TARAYICIDA AÇILDI", "PAGE OPENED IN YOUR BROWSER"));
            CoopMod.Hud(L.T("Modun sayfası tarayıcıda açıldı: ", "The mod's page opened in your browser: ") + L.ProjectPage);
        }

        private static void Fail(string what, Exception e)
        {
            LastError = what + ": " + e.GetType().Name + ": " + e.Message;
            CoopMod.Log("Menu: " + LastError);
        }

        // =====================================================================================
        // state dump and test harness
        // =====================================================================================
        internal static void WriteState(System.Text.StringBuilder sb)
        {
            sb.Append("menu_entries_added: ").Append(EntriesAdded).Append(" entry_label='").Append(_entryLabelShown ?? "-").Append("'\n");
            sb.Append("menu_in_sub: ").Append(_inSub).Append(" page=").Append(_page).Append(" part=").Append(_chunk).Append(" capacity=").Append(_capacity)
              .Append(" opened=").Append(SubOpened).Append(" actions=").Append(Actions).Append(" builds=").Append(Builds).Append('\n');
            sb.Append("menu_box: ").Append(_box).Append(" shown=").Append(BoxesShown).Append(" pastes=").Append(Pastes).Append(" ask_password=").Append(_askPwAt > 0f).Append('\n');
            sb.Append("menu_last: ").Append(Last).Append('\n');
            sb.Append("menu_error: ").Append(LastError).Append('\n');
            sb.Append("menu_items: ").Append(ItemsText()).Append('\n');
        }

        internal static string ItemsText()
        {
            if (!_inSub) return "(the CO-OP menu is not open)";
            var parts = new List<string>();
            foreach (var it in _shown) parts.Add(it.Id + "=" + it.Label + (it.Selectable ? "" : " (info)"));
            return string.Join(" | ", parts);
        }

        internal static string StateLine() => $"page={_page} part={_chunk} in_sub={_inSub} box={_box} capacity={_capacity} last='{Last}' error='{LastError}' items: {ItemsText()}";

        /// <summary>(0.15 review, for the test harness) Is one of our text boxes open now (address, name, password, port)?</summary>
        internal static bool BoxOpen => _box != BoxKind.None;

        /// <summary>
        /// Drive the menu as a player would (the main or pause menu must be up): open [page], click &lt;id&gt;, back,
        /// type &lt;text&gt; (into the open text box, then OK), ok (OK as it is), cancel (the text box), paste (Ctrl+V). Null = done, else why not.
        /// Pages: root, settings, settings/player|voice|rules|connection, players, player:&lt;id&gt;.
        /// </summary>
        internal static string Test(string what, string arg)
        {
            arg = (arg ?? "").Trim();
            switch (what)
            {
                case "open":
                {
                    BasicMenu m = null; Action back = null;
                    try
                    {
                        var pause = InterfaceManager.GetPanel<Panel_PauseMenu>();
                        var main = InterfaceManager.GetPanel<Panel_MainMenu>();
                        if (pause != null && pause.isActiveAndEnabled) { m = pause.m_BasicMenu; back = () => pause.ConfigureMenu(); }
                        else if (main != null && main.isActiveAndEnabled) { m = main.m_BasicMenu; back = () => main.ConfigureMenu(); }
                    }
                    catch (Exception e) { return "the game's menus could not be read: " + e.Message; }
                    if (m == null) return "no main or pause menu is up";
                    _menu = m; _back = back; SubOpened++;
                    string page = arg.Length == 0 ? "root" : arg.ToLowerInvariant().Replace("player ", "player:");
                    Go(page);
                    Build();
                    return _page == page || arg.Length == 0 ? null : "page '" + page + "' is not available now (showing " + _page + ")";
                }
                case "click":
                {
                    if (!_inSub) return "the CO-OP menu is not open";
                    foreach (var it in _shown)
                        if (it.Id == arg || EntryId + "_" + it.Id == arg)
                        {
                            if (!it.Selectable) return "item " + arg + " cannot be chosen";
                            Run(it);
                            return null;
                        }
                    return "no item " + arg + " (items: " + ItemsText() + ")";
                }
                case "back":
                    if (!_inSub) return "the CO-OP menu is not open";
                    BackAction();
                    return null;
                case "type":
                case "cancel":
                case "ok":
                {
                    if (_box == BoxKind.None) return "no text box of ours is open";
                    try
                    {
                        var conf = InterfaceManager.GetPanel<Panel_Confirmation>();
                        if (conf == null) return "no confirmation panel";
                        if (what == "cancel") { conf.OnCancel(); return null; }
                        if (what == "ok") { conf.OnConfirm(); return null; } // as it is (after a paste, say)
                        var field = conf.m_CurrentGroup?.m_InputField;
                        if (field == null) return "the text box has no input field";
                        field.SetText(arg);
                        try { if (field.m_Input != null) field.m_Input.value = arg; } catch { }
                        conf.OnConfirm();
                        return null;
                    }
                    catch (Exception e) { return what + " failed: " + e.Message; }
                }
                case "paste":
                    return Paste() ? null : "nothing pasted (no box of ours open, or nothing usable on the clipboard)";
                default:
                    return "usage: open [root|settings|settings/player|settings/voice|settings/rules|settings/connection|players|player:<id>] | click <id> | back | type <text> | ok | cancel | paste (menu2 also: items, status, players)";
            }
        }
    }

    [HarmonyPatch(typeof(Panel_MainMenu), nameof(Panel_MainMenu.ConfigureMenu))]
    internal static class CoopMenuMainPatch
    {
        private static void Postfix(Panel_MainMenu __instance)
        {
            try { var p = __instance; CoopMenu.AddEntry(p.m_BasicMenu, () => p.ConfigureMenu()); }
            catch (Exception e) { CoopMod.Log("Menu (main): " + e.Message); }
        }
    }

    [HarmonyPatch(typeof(Panel_PauseMenu), nameof(Panel_PauseMenu.ConfigureMenu))]
    internal static class CoopMenuPausePatch
    {
        private static void Postfix(Panel_PauseMenu __instance)
        {
            try { var p = __instance; CoopMenu.AddEntry(p.m_BasicMenu, () => p.ConfigureMenu()); }
            catch (Exception e) { CoopMod.Log("Menu (pause): " + e.Message); }
        }
    }
}
