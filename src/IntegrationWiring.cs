using System;
using System.Collections.Generic;
using System.Globalization;
using Il2Cpp;
using MelonLoader;
using UnityEngine;

namespace TLDCoop
{
    /// <summary>
    /// 0.15 integration: the links between the work packages that belong to no single package (each one was asked for in a
    /// package's report under "needs from"; reports/integration-needs.md lists them). Installed once, after every module
    /// (one line at the end of the 0.15 marker block in CoopMod), so everything it links already exists. Every link is in
    /// its own try/catch: one that fails is logged and the others still go in.
    /// </summary>
    internal static class IntegrationWiring
    {
        private static int _ok, _all;
        private static string _failed = "";
        private static readonly Dictionary<byte, float> _limp = new();
        private static float _nextLimp;

        internal static void Install(CoopMod mod)
        {
            // scene-state messages that start with the scene name and whose handlers relay first, then honour
            // Network.RelayOnly: a kept copy that a region copy already contains is then passed on, not applied again
            Step("scene-change kinds", () =>
            {
                foreach (var m in new[] { Msg.PotState, Msg.FireEvent, Msg.StructState, Msg.InteractState, Msg.InteractBlob })
                    Network.AddSceneChange(m);
            });
            // wp15 x wp7: the session guard tells the player itself while it reconnects or after a deliberate host close;
            // the menu asks it first (and clears its player list either way)
            Step("session", () =>
            {
                CoopMod.JoinFailHandledElsewhere = (code, wasIn) => SessionGuard.TakesOverJoinFailure((int)code, wasIn);
                CoopMod.SessionLineOverride = SessionGuard.ReconnectLine;
                CoopMod.AwayPlayers = AwayRows;
            });
            // wp14 x wp7: a friend's condition in the player list
            Step("vitals line", () => CoopMod.VitalsLine = Vitals.Line);
            // wp12 x wp4: a keypad a friend opened opens its locks here under wp4's own applying flag (wp4 owns Lock)
            Step("keypads", () => InteractSync.KeypadUnlock = StructureSync.OpenLockForKeypad);
            // wp4 x wp9: a travois is a big-carry object wp4 sends; the item sync must not lay a loose copy of it
            Step("travois owner", () => ItemSync.AddOwner("travois (wp4)", IsTravois));
            // wp16: items other modules own are not loose items in the audit either; the modules' sections
            Step("audit", () =>
            {
                Audit.NotLoose = g => ItemSync.OwnedElsewhere(g) || ItemSync.CookingOwnsLoose(g);
                Audit.AddSection("objects", ObjectSync.AuditLines, 0.5f, 0f);
                Audit.AddSection("interact", InteractLines, 0.6f, 0f);
                Audit.AddSection("structures", StructureSync.AuditLines, 1.5f, 0.15f);
                Audit.AddSection("cooking", ItemSync.CookingAuditLines, 0.5f, 0f);
                Audit.AddSection("aurora", AuroraLines, 1f, 0f);
            });
            // wp14 x wp1: a friend with a sprained ankle limps
            Step("limp", () =>
            {
                mod.Net.OnRemoteLeft += id => _limp.Remove(id);
                mod.Net.OnStopped += () => _limp.Clear();
                CoopMod.AddTick("Integration: limp", _ => LimpTick(mod));
            });
            // wp7: the modules' own settings in the CO-OP > SETTINGS pages
            Step("settings", () => mod.DefineModuleSettings());
            Step("state", () => TestHarness.AddState("integration", () =>
                $"links={_ok}/{_all}{(_failed.Length > 0 ? " failed=" + _failed : "")} scene_change_kinds={Count(Network.SceneChangeKinds)}"
                + $" handler_errors={Network.HandlerErrors} last_handler_error={Network.LastHandlerError} limping={LimpingNow()}"));
            CoopMod.Log($"Integration wiring: {_ok} of {_all} links between the modules in place" + (_failed.Length > 0 ? " (failed: " + _failed + ")" : ""));
        }

        private static void Step(string what, Action a)
        {
            _all++;
            try { a(); _ok++; }
            catch (Exception e) { _failed += (_failed.Length > 0 ? "," : "") + what; CoopMod.Log($"Integration wiring: {what}: {e.Message}"); }
        }

        private static int Count(IEnumerable<Msg> e) { int n = 0; foreach (var _ in e) n++; return n; }

        // ---------------- session (wp15) ----------------
        private static IEnumerable<KeyValuePair<string, string>> AwayRows()
        {
            var rows = new List<KeyValuePair<string, string>>();
            foreach (var (name, secs) in SessionGuard.RecentlyLost())
            {
                string t = $"{secs / 60}:{secs % 60:00}";
                rows.Add(new KeyValuePair<string, string>(name, L.T($"BAĞLANTISI KOPTU, DÖNEBİLİR ({t})", $"CONNECTION LOST, MAY COME BACK ({t})")));
            }
            return rows;
        }

        // ---------------- travois (wp4) ----------------
        private static bool IsTravois(GearItem gi)
        {
            try { return gi != null && gi.m_Travois != null; } catch { return false; }
        }

        // ---------------- limp (wp14 -> wp1) ----------------
        private static void LimpTick(CoopMod mod)
        {
            float now = Time.realtimeSinceStartup;
            if (now < _nextLimp || mod.Net.Mode == NetMode.Off) return;
            _nextLimp = now + 0.5f;
            foreach (var id in mod.Net.Remotes.Keys)
            {
                float want = 0f;
                try { if (Vitals.Limping(id)) want = 0.8f; } catch { }
                if (_limp.TryGetValue(id, out var had) && Mathf.Abs(had - want) < 0.01f) continue;
                _limp[id] = want;
                try { mod.Players.SetGaitModifier(id, want); } catch { }
            }
        }

        private static int LimpingNow() { int n = 0; foreach (var v in _limp.Values) if (v > 0f) n++; return n; }

        // ---------------- audit feeds (wp16 record format: "[id:<guid> ]<kind>[@x,y,z][=<value>]", invariant numbers) ----------------
        internal static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        internal static string At(Vector3 p) => string.Format(Inv, "{0:0.00},{1:0.00},{2:0.00}", p.x, p.y, p.z);
        internal static string Rec(string id, string kind, Vector3 pos, string value) =>
            (string.IsNullOrEmpty(id) ? "" : "id:" + id + " ") + kind + "@" + At(pos) + (value == null ? "" : "=" + value);

        /// <summary>A scene object's name without the "(n)" and "(Clone)" the engine adds: the same object in every game.</summary>
        internal static string CleanName(string n)
        {
            n = (n ?? "?").Replace("(Clone)", "").Trim();
            int p = n.LastIndexOf(" (", StringComparison.Ordinal);
            if (p > 0 && n.EndsWith(")", StringComparison.Ordinal)) n = n.Substring(0, p);
            return n.Replace('=', '_').Replace('@', '_');
        }

        /// <summary>wp12's "kind id state" lines in the record format (a guid is the id; "name@x,y,z" keeps its place).</summary>
        private static IEnumerable<string> InteractLines(string scene)
        {
            var res = new List<string>();
            foreach (var line in InteractSync.AuditLines())
            {
                int a = line.IndexOf(' '), b = line.LastIndexOf(' ');
                if (a <= 0 || b <= a) { res.Add(line.Replace('=', '_')); continue; }
                string kind = line.Substring(0, a), id = line.Substring(a + 1, b - a - 1), state = line.Substring(b + 1);
                res.Add(id.IndexOf('@') >= 0 ? $"{kind} {id}={state}" : $"id:{id} {kind}={state}");
            }
            return res;
        }

        /// <summary>wp13's one aurora line, one record per value, so a difference names what differs.</summary>
        private static IEnumerable<string> AuroraLines(string scene)
        {
            var res = new List<string>();
            foreach (var part in GlobalSync.AuditLine().Split(' ', StringSplitOptions.RemoveEmptyEntries)) res.Add(part);
            return res;
        }
    }

    // ---------------- wp3: broken-down objects and plants (game lists, as ObjectSync reads them) ----------------
    internal static partial class ObjectSync
    {
        internal static IEnumerable<string> AuditLines(string scene)
        {
            var res = new List<string>();
            foreach (byte kind in new[] { KBreak, KPlant })
            {
                foreach (var go in All(kind))
                {
                    try
                    {
                        var r = RefOf(kind, go);
                        string state;
                        if (kind == KBreak) state = go.activeSelf ? "whole" : "broken";
                        else { var h = go.GetComponent<Harvestable>(); state = h == null ? "?" : h.m_Harvested ? "harvested" : "ready"; }
                        res.Add(IntegrationWiring.Rec(r.Guid, (kind == KBreak ? "bd " : "plant ") + IntegrationWiring.CleanName(r.Name), r.Pos, state));
                    }
                    catch { }
                }
            }
            return res;
        }
    }

    // ---------------- wp4: snow shelters, rock caches, ropes, ice holes (the game's own lists) ----------------
    internal sealed partial class StructureSync
    {
        internal static IEnumerable<string> AuditLines(string scene)
        {
            var res = new List<string>();
            try
            {
                var l = SnowShelterManager.m_SnowShelters;
                for (int i = 0; l != null && i < l.Count; i++)
                {
                    try { var s = l[i]; if (s == null) continue; res.Add(IntegrationWiring.Rec(ItemSync.GuidOf(s.gameObject), "shelter", s.transform.position, null)); } catch { }
                }
            }
            catch (Exception e) { res.Add("#error=shelters " + e.Message.Replace('=', '_')); }
            try
            {
                var l = RockCacheManager.s_RockCacheList;
                for (int i = 0; l != null && i < l.Count; i++)
                {
                    try { var c = l[i]; if (c == null || !c.gameObject.activeInHierarchy) continue; res.Add(IntegrationWiring.Rec(ItemSync.GuidOf(c.gameObject), "rockcache", c.transform.position, null)); } catch { }
                }
            }
            catch (Exception e) { res.Add("#error=rockcaches " + e.Message.Replace('=', '_')); }
            try
            {
                var l = RopeAnchorPoint.s_RopeAnchorPoints;
                for (int i = 0; l != null && i < l.Count; i++)
                {
                    try { var a = l[i]; if (a == null) continue; res.Add(IntegrationWiring.Rec(ItemSync.GuidOf(a.gameObject), "rope", a.transform.position, a.m_RopeDeployed ? "deployed" : "up")); } catch { }
                }
            }
            catch (Exception e) { res.Add("#error=ropes " + e.Message.Replace('=', '_')); }
            try
            {
                var l = IceFishingHole.s_IceFishingHoles;
                for (int i = 0; l != null && i < l.Count; i++)
                {
                    try
                    {
                        var h = l[i]; if (h == null) continue;
                        res.Add(IntegrationWiring.Rec(ItemSync.GuidOf(h.gameObject), "icehole", h.transform.position, h.NormalizedFrozen.ToString("0.00", IntegrationWiring.Inv)));
                    }
                    catch { }
                }
            }
            catch (Exception e) { res.Add("#error=iceholes " + e.Message.Replace('=', '_')); }
            return res;
        }
    }

    // ---------------- wp5: what stands and cooks on the cooking places ----------------
    internal sealed partial class ItemSync
    {
        internal static IEnumerable<string> CookingAuditLines(string scene)
        {
            var res = new List<string>();
            foreach (var pot in UnityEngine.Object.FindObjectsOfType<CookingPotItem>())
            {
                try
                {
                    if (pot == null || !pot.gameObject.activeInHierarchy) continue;
                    bool standIn = false; try { standIn = pot.IsDummyPot(); } catch { }
                    if (pot.m_GearPlacePointAttachedTo == null && !standIn) continue; // a pot in a bag or lying loose is the item sync's
                    string what;
                    var food = pot.m_GearItemBeingCooked;
                    if (food != null) what = PrefabName(food.gameObject) + " " + pot.m_CookingState;
                    else if (pot.m_LitersSnowBeingMelted.m_Units > 0) what = "snow";
                    else if (pot.m_LitersWaterBeingBoiled.m_Units > 0) what = "water " + pot.m_CookingState;
                    else what = "empty";
                    res.Add(IntegrationWiring.Rec(standIn ? null : GuidOf(pot.gameObject), standIn ? "standin" : PrefabName(pot.gameObject), pot.transform.position, what));
                }
                catch { }
            }
            return res;
        }
    }

    // ---------------- wp7: the 0.15 modules' own settings in CO-OP > SETTINGS ----------------
    public sealed partial class CoopMod
    {
        private static readonly string[] WaveChoices = { "G", "H", "J", "K", "N", "U", "O", "Y", "Z", "X", "P", "" };

        /// <summary>
        /// The modules create their settings when they install (after the menu defined its own), so they join the menu here.
        /// None is a host rule: each player decides for their own game. All take effect at once (the modules read them live;
        /// the two that are read once get a reload).
        /// </summary>
        internal void DefineModuleSettings()
        {
            static MelonPreferences_Entry<T> E<T>(string id) { try { return MelonPreferences.GetEntry<T>("TLDCoop", id); } catch { return null; } }
            int before = MenuSettings.Count;

            // ---- player: how friends look here ----
            var fx = E<bool>("ArkadasEfektleri");
            if (fx != null) Toggle("friendsfx", "player", fx, "ARKADAŞ EFEKTLERİ", "FRIENDS' EFFECTS",
                "Arkadaşlarının atış sesi, namlu alevi, işaret fişeği ışığı, boğuşma ve acı sesleri burada duyulur ve görülür; kapalıyken hiçbiri çalınmaz (dost ateşi ve hayvanların tepkisi yine çalışır).",
                "Friends' shots, muzzle flashes, flare light, struggles and cries are heard and seen here; off: none of it is played (friendly fire and the animals' reactions still work).");
            var anim = E<bool>("HayvanDovusAnimasyonu");
            if (anim != null) Toggle("animalfight", "player", anim, "HAYVAN DÖVÜŞ ANİMASYONU", "ANIMAL FIGHT ANIMATION",
                "Arkadaşınla boğuşan hayvan oyunun kendi animasyonuyla görünür; kapalıyken yalnızca yerinde atılır (izlerken kameran ya da kontrollerin tuhaflaşırsa kapat).",
                "An animal fighting your friend uses the game's own animation; off: it only lunges in place (switch off if your camera or controls act up while you watch).");
            // (0.15 review) wp11's names on hover and friends on the map had no switch at all (only the test command "pres"), and the
            // owner chose a game without name tags or map markers (Nov 2026): one setting each, OFF by default — a player who wants
            // them turns them on in CO-OP > SETTINGS > PLAYER. Presence's own
            // ticks take the name and the markers away when its flag goes off.
            MelonPreferences_Entry<bool> names = null, onMap = null;
            try
            {
                var pcat = MelonPreferences.GetCategory("TLDCoop");
                names = pcat?.CreateEntry("ArkadasAdlari", false, "Look at a friend and you see their name; off = no names / Bir arkadasina bakinca adi gorunur; kapatilirsa ad gosterilmez");
                onMap = pcat?.CreateEntry("HaritadaArkadaslar", false, "Friends are marked on your map; off = no markers / Arkadaslarin haritanda isaretlenir; kapatilirsa isaret yok");
            }
            catch (Exception e) { Log("Menu: presence settings: " + e.Message); }
            void ApplyPresence() { try { if (names != null) Presence.NamesOn = names.Value; if (onMap != null) Presence.MapOn = onMap.Value; } catch { } }
            ApplyPresence();
            if (names != null) Toggle("friendnames", "player", names, "ARKADAŞ ADLARI", "FRIENDS' NAMES",
                "Bir arkadaşına bakınca adı görünür; kapalıyken ad gösterilmez.", "Look at a friend and you see their name; off: no names are shown.", ApplyPresence);
            if (onMap != null) Toggle("friendsmap", "player", onMap, "HARİTADA ARKADAŞLAR", "FRIENDS ON THE MAP",
                "Haritanda arkadaşlarının nerede olduğu işaretlenir; kapalıyken işaret yok.", "Your map marks where your friends are; off: no markers.", ApplyPresence);

            // ---- voice and keys: what is heard of friends, and the wave key ----
            var bv = E<bool>("ArkadasVucutSesleri");
            if (bv != null) Toggle("bodyvoice", "voice", bv, "ARKADAŞ VÜCUT SESLERİ", "FRIENDS' BODY SOUNDS",
                "Arkadaşlarının öksürüğü, acısı, titremesi ve nefes nefese kalması figürlerinde duyulur.", "Your friends' coughing, pain, shivering and panting are heard at their figure.");
            var be = E<bool>("ArkadasYemeSesleri");
            if (be != null) Toggle("bodyeat", "voice", be, "ARKADAŞ YEME SESLERİ", "FRIENDS' EATING SOUNDS",
                "Arkadaşlarının yeme, içme ve ilk yardım sesleri duyulur.", "Your friends' eating, drinking and first-aid sounds are heard.");
            var bj = E<bool>("ArkadasIsSesleri");
            if (bj != null) Toggle("bodyjob", "voice", bj, "ARKADAŞ İŞ SESLERİ", "FRIENDS' JOB SOUNDS",
                "Arkadaşlarının yaptığı işlerin alet sesleri (üretim, tamir, balık...) ellerinde duyulur.", "The tool sounds of your friends' jobs (crafting, repairing, fishing...) are heard at their hands.");
            var bs = E<bool>("VucutSesleriniPaylas");
            if (bs != null) Toggle("bodyshare", "voice", bs, "SESLERİMİ PAYLAŞ", "SHARE MY SOUNDS",
                "Karakterinin vücut, yemek ve iş seslerini arkadaşların duyar; kapalıyken mod oyunun seslerine hiç bakmaz.", "Your friends hear your survivor's body, eating and job sounds; off: the mod does not look at the game's sounds at all.");
            var wave = E<string>("SelamTusu");
            if (wave != null)
            {
                bool Taken(string k) => k.Length > 0 && (string.Equals(k, ModKeys.Talk.Name, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(k, ModKeys.Whistle.Name, StringComparison.OrdinalIgnoreCase) || string.Equals(k, ModKeys.Give.Name, StringComparison.OrdinalIgnoreCase));
                string Cur() => (wave.Value ?? "").Trim().ToUpperInvariant();
                AddSetting(new CoopSetting
                {
                    Id = "wavekey", Page = "voice", NameTr = "SELAM TUŞU", NameEn = "WAVE KEY",
                    DescTr = "Figürün arkadaşlarına el sallar. Her seçişte sıradaki boş tuşa geçer; KAPALI da seçeneklerden biri.",
                    DescEn = "Your figure waves at your friends. Each choice moves to the next free key; OFF is one of the choices.",
                    Shown = () => Cur().Length == 0 || Cur() == "OFF" ? L.T("KAPALI", "OFF") : Cur(), Raw = () => Cur().Length == 0 ? "off" : Cur(),
                    Next = () =>
                    {
                        int at = Array.IndexOf(WaveChoices, Cur());
                        for (int n = 1; n <= WaveChoices.Length; n++)
                        {
                            string c = WaveChoices[(at + n + WaveChoices.Length) % WaveChoices.Length];
                            if (Taken(c) || (c.Length > 0 && GameUsesKey(c))) continue;
                            wave.Value = c; return;
                        }
                    },
                    Set = t =>
                    {
                        t = (t ?? "").Trim().ToUpperInvariant();
                        if (t == "OFF" || t == "-" || t == "NONE") t = "";
                        if (t.Length > 0 && (!ModKeys.TryParse(t, out int vk, out _) || (vk >= 0x72 && vk <= 0x7A))) return "a letter, a digit, F1, F2, F12 or off";
                        if (Taken(t)) return "that key already does something else in the mod";
                        wave.Value = t; return null;
                    },
                    Applied = Activity.ReloadWaveKey,
                });
            }

            // ---- sharing: what this game shares with friends ----
            var off = E<string>("EtkilesimKapali");
            if (off != null) AddSetting(new CoopSetting
            {
                Id = "interactoff", Page = "sharing", Typed = true, MaxLength = 120, AllowBlank = true,
                NameTr = "PAYLAŞILMAYAN ETKİLEŞİMLER", NameEn = "INTERACTIONS NOT SHARED",
                DescTr = "Paylaşılmayan dünya etkileşimleri, virgülle: door, container, safe, keypad, switch, aswitch, valve, lift, bed, car ya da all; boş = hepsi paylaşılır.",
                DescEn = "World interactions that are not shared, comma separated: door, container, safe, keypad, switch, aswitch, valve, lift, bed, car or all; empty = all shared.",
                Shown = () => string.IsNullOrWhiteSpace(off.Value) ? L.T("YOK", "NONE") : off.Value, Raw = () => off.Value ?? "",
                Set = t => { off.Value = (t ?? "").Trim().ToLowerInvariant(); return null; },
                Applied = InteractSync.ReloadOffSetting,
            });
            var keys = E<string>("KuresalDurumlar");
            if (keys != null) AddSetting(new CoopSetting
            {
                Id = "worldstates", Page = "sharing", Typed = true, MaxLength = 120, AllowBlank = true,
                NameTr = "SUNUCUDAN DÜNYA DURUMLARI", NameEn = "WORLD STATES FROM THE HOST",
                DescTr = "Oyun sırasında sunucudan kopyalanan dünya durumları, virgülle: beachcombing, aurorascreens, transmitters (bilinen ama kapalı: toxicfog, packs). Sorun çıkaranı sil.",
                DescEn = "World-level states copied from the host while playing, comma separated: beachcombing, aurorascreens, transmitters (known but off: toxicfog, packs). Remove one that causes trouble.",
                Shown = () => string.IsNullOrWhiteSpace(keys.Value) ? L.T("YOK", "NONE") : keys.Value, Raw = () => keys.Value ?? "",
                Set = t => { keys.Value = (t ?? "").Trim().ToLowerInvariant(); return null; },
            });
            var aur = E<bool>("KutupIsiklariSunucudan");
            if (aur != null) Toggle("aurorahost", "sharing", aur, "KUTUP IŞIKLARI SUNUCUDAN", "AURORA FROM THE HOST",
                "Sunucunun kutup ışıkları (hangi tellerin ve lambaların çalıştığı) herkesin olur; kapalıyken her oyun kendisi karar verir (gökyüzü yine sunucunun havasını izler).",
                "The host's aurora (which live wires and lights work) is everyone's; off: each game decides its own (the sky still follows the host's weather).");
            var train = E<bool>("TrenBolgedeYalniz"); // made only on game 2.60
            if (train != null) Toggle("trainalone", "sharing", train, "TREN SADECE YALNIZKEN", "TRAIN ONLY WHEN ALONE",
                "Oyun 2.60 buharlı treni yalnızca bölgesinde başka oyuncu yokken hareket eder (güvenli); kapalıyken arkadaşın kopyası sürücüyü izler (deneysel).",
                "The 2.60 steam train moves only while no other player is in its region (safe); off: friends' copies follow the driver (experimental).");

            // ---- connection: the session guard (wp15) ----
            var autosave = E<int>("SunucuOtoKayitDakika");
            if (autosave != null) Steps("autosave", "connection", () => autosave.Value, v => autosave.Value = v, new[] { 0, 5, 10, 15, 30 }, 0, 240, " dk", " min",
                "SUNUCU OTOMATİK KAYIT", "HOST AUTOSAVE",
                "Arkadaşlar bağlıyken ortak dünya bu kadar dakikada bir ve biri ayrılınca kaydedilir (0 = yalnızca oyunun kendi kayıtları).",
                "While friends are connected the shared world is saved every this many minutes and soon after one leaves (0 = only the game's own saves).");
            var rec = E<bool>("YenidenBaglan");
            if (rec != null) Toggle("reconnect", "connection", rec, "YENİDEN BAĞLAN", "RECONNECT",
                "Bağlantı koparsa oyun bir dakika boyunca kendiliğinden yeniden dener ve aynı dünyada devam edersin.",
                "If the connection is lost, the game tries again by itself for a minute and you carry on in the same world.");

            Log($"Menu: {MenuSettings.Count - before} module setting(s) added to CO-OP > SETTINGS");
        }
    }
}
