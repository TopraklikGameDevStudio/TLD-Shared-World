using System;
using System.Collections.Generic;
using Il2Cpp;
using UnityEngine;

namespace TLDCoop
{
    /// <summary>
    /// Friends on the game's map (Panel_Map). While the map is open, every friend who is outdoors in the region the map
    /// shows gets a copy of the game's own "you are here" marker in a colour of their own, with their name under it in
    /// the map's own lettering; friends who are indoors or in another region are named on one line at the edge.
    ///
    /// The marker is placed the way the game places its own: Panel_Map.WorldPositionToMapPosition(region, world position)
    /// under the same parent as the player's marker (and WorldRotationToMapRotation for the way they face). Whether that
    /// really is where the game puts its own marker is checked on the spot when the player's marker is showing
    /// ("calib" in the state line). The copies exist only while the map is open: made when it opens, moved ten times
    /// a second, destroyed when it closes, when the scene changes or the session ends.
    /// </summary>
    internal static partial class Presence
    {
        private sealed class Marker
        {
            public GameObject Icon, LabelGo;
            public UILabel Label;
            public string Name;
        }

        private static readonly Dictionary<byte, Marker> _markers = new();
        private static readonly List<(byte Id, string Scene, Vector3 Pos, float Age)> _friendsNow = new();
        private static Panel_Map _map; private static float _nextMapLook, _nextMapUpdate, _nextInfo, _nextCalib;
        private static bool _mapOpen, _mapBroken, _regionByIndex = true, _calibDone;
        private static int _indexAtOpen;
        private static GameObject _infoGo; private static UILabel _infoLabel; private static string _infoText;

        internal static int MapOpens, MarkersMade, MarkersNow, MapErrors;
        internal static string MapCalib = "not checked yet", MapRegion = "-", MapLast = "-";

        private static readonly Color[] MarkerColours =
        {
            new Color(1.00f, 0.62f, 0.18f), // orange
            new Color(0.35f, 0.85f, 1.00f), // light blue
            new Color(0.55f, 1.00f, 0.45f), // green
            new Color(1.00f, 0.55f, 0.85f), // pink
        };

        private static void MapOops(string where, Exception e)
        {
            MapErrors++;
            Oops("map: " + where, e);
        }

        /// <summary>scene = null: not playing (a menu, a loading screen): whatever was put on the map is taken off.</summary>
        private static void MapTick(string scene)
        {
            if (scene == null || !MapOn || _mapBroken) { if (_mapOpen) MapClose("not playing"); return; }
            float now = Time.realtimeSinceStartup;
            if (_map == null)
            {
                if (now < _nextMapLook) return;
                _nextMapLook = now + 2f;
                try { _map = InterfaceManager.GetPanel<Panel_Map>(); } catch { }
                if (_map == null) return;
            }
            bool open = false;
            try { open = _map.IsEnabled(); } catch { _map = null; }
            if (!open) { if (_mapOpen) MapClose("the map was closed"); return; }
            if (!_mapOpen)
            {
                _mapOpen = true; MapOpens++; _nextMapUpdate = 0f; _nextInfo = 0f; _nextCalib = 0f; _calibDone = false;
                try { _indexAtOpen = _map.m_RegionSelectedIndex; } catch { _indexAtOpen = -1; }
                CheckRegionNaming(_map);
            }
            if (now < _nextMapUpdate) return;
            _nextMapUpdate = now + 0.1f;
            try { MapUpdate(_map, scene, now); }
            catch (Exception e) { MapOops("updating the markers", e); if (MapErrors >= 5) { _mapBroken = true; MapClose("too many errors"); CoopMod.Log("Presence: the friends' map markers keep failing: switched off for this run of the game"); } }
        }

        private static bool Same(string a, string b) => !string.IsNullOrEmpty(a) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The map opens on the region the player is in. If the name this mod reads for "the region shown" is not that
        /// one, its reading of the game's region list is wrong on this game version: then only the current region is trusted.
        /// </summary>
        private static void CheckRegionNaming(Panel_Map map)
        {
            try
            {
                string byIndex = RegionByIndex(map), current = map.GetMapNameOfCurrentScene();
                _regionByIndex = byIndex != null && (string.IsNullOrEmpty(current) || Same(byIndex, current));
                if (!_regionByIndex && _said.Add("region naming"))
                    CoopMod.Log($"Presence: the map opened on '{current}' but the region list says '{byIndex ?? "-"}': friends are marked on the current region's map only");
            }
            catch (Exception e) { _regionByIndex = false; MapOops("reading which region the map shows", e); }
        }

        private static string RegionByIndex(Panel_Map map)
        {
            var names = map.m_UnlockedRegionNames; int i = map.m_RegionSelectedIndex;
            return names != null && i >= 0 && i < names.Count ? names[i] : null;
        }

        /// <summary>The region whose map is on screen (null = cannot tell, or the world map is up).</summary>
        private static string RegionShown(Panel_Map map)
        {
            try { if (map.IsWorldMapActive()) return null; } catch { }
            try
            {
                if (_regionByIndex) return RegionByIndex(map);
                // the list cannot be trusted: the current region, as long as the player has not turned the page
                return map.m_RegionSelectedIndex == _indexAtOpen ? map.GetMapNameOfCurrentScene() : null;
            }
            catch { return null; }
        }

        /// <summary>Every friend this game has heard from lately: id, scene, position (the test figure is in the local scene).</summary>
        private static void CollectFriends(string scene)
        {
            _friendsNow.Clear();
            foreach (var s in _mod.Players.Snapshot())
                if (s.HasState && s.Age < 15f && !string.IsNullOrEmpty(s.Scene)) _friendsNow.Add((s.Id, s.Scene, s.Pos, s.Age));
            if (_mod.Players.PreviewOn && !_mod.Net.Remotes.ContainsKey(RemotePlayers.PreviewId))
            {
                var root = RootOf(RemotePlayers.PreviewId);
                if (root != null) _friendsNow.Add((RemotePlayers.PreviewId, scene, root.position, 0f));
            }
        }

        private static void MapUpdate(Panel_Map map, string scene, float now)
        {
            string region = RegionShown(map);
            MapRegion = region ?? "-";
            var playerIcon = map.m_PlayerIcon;
            if (playerIcon == null) { if (_said.Add("no player icon")) CoopMod.Log("Presence: the map has no player marker to copy: friends are named on the line only"); }
            if (!_calibDone && now >= _nextCalib && region != null && playerIcon != null) { _nextCalib = now + 1f; Calibrate(map, region, playerIcon); }

            CollectFriends(scene);
            int shown = 0;
            System.Text.StringBuilder line = null;
            foreach (var f in _friendsNow)
            {
                bool here = region != null && playerIcon != null && OnThisMap(map, f.Scene, region);
                if (here)
                {
                    var m = Ensure(f.Id, playerIcon, map);
                    if (m != null && Place(m, map, region, playerIcon, f.Id, f.Pos)) { shown++; continue; }
                }
                else if (_markers.TryGetValue(f.Id, out var old)) Show(old, false);
                (line ??= new System.Text.StringBuilder()).Append(line.Length > 0 ? "   ·   " : "").Append(NameOf(f.Id)).Append(": ").Append(Whereabouts(map, f.Scene, scene, region));
            }
            // markers of friends who left
            _gone.Clear();
            foreach (var id in _markers.Keys) { bool still = false; foreach (var f in _friendsNow) if (f.Id == id) { still = true; break; } if (!still) _gone.Add(id); }
            foreach (var id in _gone) { Scrap(_markers[id]); _markers.Remove(id); }
            MarkersNow = shown;
            if (now >= _nextInfo) { _nextInfo = now + 0.5f; Info(map, line?.ToString()); }
            MapLast = $"region={MapRegion} friends={_friendsNow.Count} marked={shown}";
        }

        // scene -> "is outdoors and drawn on the map of <region>" ("" = no): asked of the game once per scene, not ten times a second
        private static readonly Dictionary<string, string> _sceneMap = new();
        /// <summary>
        /// Is a friend in that scene somewhere the shown map covers with real positions? Yes for the region's own scene;
        /// also for an outdoor scene the game draws on that region's map under another name. Never for an indoor scene:
        /// its positions mean nothing on the region's map.
        /// </summary>
        private static bool OnThisMap(Panel_Map map, string friendScene, string region)
        {
            if (Same(friendScene, region)) return true;
            if (string.IsNullOrEmpty(friendScene)) return false;
            if (!_sceneMap.TryGetValue(friendScene, out var on))
            {
                on = "";
                try { if (GameManager.IsOutDoorsScene(friendScene)) on = map.GetMapNameOfScene(friendScene) ?? ""; } catch { }
                if (_sceneMap.Count > 200) _sceneMap.Clear();
                _sceneMap[friendScene] = on;
            }
            return on.Length > 0 && Same(on, region);
        }

        /// <summary>Where a friend without a marker is, in words.</summary>
        private static string Whereabouts(Panel_Map map, string friendScene, string localScene, string region)
        {
            if (Same(friendScene, localScene)) return L.T("yanında, içeride", "indoors, with you");
            string parent = null;
            try { parent = map.GetMapNameOfScene(friendScene); } catch { }
            string name = null;
            try { name = InterfaceManager.GetNameForScene(friendScene); } catch { }
            if (string.IsNullOrEmpty(name) || Same(name, friendScene)) name = null;
            if (region != null && Same(parent, region))
                return name != null ? L.T($"bu bölgede, içeride ({name})", $"indoors in this region ({name})") : L.T("bu bölgede, içeride", "indoors in this region");
            return name ?? L.T("başka bir bölgede", "in another region");
        }

        // ---- the player's marker and WorldPositionToMapPosition: do they agree? (only when the game shows its marker) ----
        private static bool _worldSpace;
        private static void Calibrate(Panel_Map map, string region, Transform playerIcon)
        {
            try
            {
                if (!playerIcon.gameObject.activeInHierarchy) { MapCalib = "the game's own marker is hidden: placed by WorldPositionToMapPosition, unchecked"; return; }
                if (!Same(region, map.GetMapNameOfCurrentScene())) return;
                var me = GameManager.GetPlayerTransform(); if (me == null) return;
                var want = map.WorldPositionToMapPosition(region, me.position);
                var lp = playerIcon.localPosition; var wp = playerIcon.position;
                float dl = MathF.Sqrt((want.x - lp.x) * (want.x - lp.x) + (want.y - lp.y) * (want.y - lp.y));
                float dw = MathF.Sqrt((want.x - wp.x) * (want.x - wp.x) + (want.y - wp.y) * (want.y - wp.y));
                _calibDone = true;
                if (dl <= 3f) { _worldSpace = false; MapCalib = FormattableString.Invariant($"ok: the game's marker is where the mod would put it (off by {dl:0.0})"); }
                else if (dw <= 0.01f) { _worldSpace = true; MapCalib = "ok: the game's marker uses the value as a world position; the mod does the same"; }
                else MapCalib = FormattableString.Invariant($"MISMATCH: game marker local {lp.x:0.0},{lp.y:0.0} / world {wp.x:0.000},{wp.y:0.000}, mod would put it at {want.x:0.0},{want.y:0.0}");
                CoopMod.Log("Presence: map marker check: " + MapCalib);
            }
            catch (Exception e) { _calibDone = true; MapOops("checking the marker's place", e); }
        }

        // ---- the copies ----
        private static Marker Ensure(byte id, Transform playerIcon, Panel_Map map)
        {
            _markers.TryGetValue(id, out var m);
            bool alive = false;
            try { alive = m != null && m.Icon != null; } catch { }
            if (alive) return m;
            try
            {
                m = new Marker { Name = NameOf(id) };
                m.Icon = UnityEngine.Object.Instantiate(playerIcon.gameObject, playerIcon.parent);
                m.Icon.name = "TLDCoop_MapFriend_" + id;
                Tame(m.Icon);
                var colour = MarkerColours[id % MarkerColours.Length];
                try
                {
                    var widgets = m.Icon.GetComponentsInChildren<UIWidget>(true);
                    for (int i = 0; widgets != null && i < widgets.Length; i++) if (widgets[i] != null) widgets[i].color = colour;
                }
                catch (Exception e) { MapOops("colouring a marker", e); }
                // the name, in the lettering the map uses for its place names
                try
                {
                    var prefab = map.m_TextPrefab;
                    if (prefab != null)
                    {
                        m.LabelGo = UnityEngine.Object.Instantiate(prefab, playerIcon.parent);
                        m.LabelGo.name = "TLDCoop_MapFriendName_" + id;
                        Tame(m.LabelGo);
                        m.Label = m.LabelGo.GetComponentInChildren<UILabel>(true);
                        if (m.Label != null)
                        {
                            m.Label.text = m.Name; m.Label.color = colour;
                            try { m.Label.gameObject.SetActive(true); } catch { }
                        }
                    }
                }
                catch (Exception e) { MapOops("making a name for a marker", e); m.LabelGo = null; m.Label = null; }
                _markers[id] = m; MarkersMade++;
                CoopMod.Log($"Presence: {m.Name} is marked on the map{(m.Label != null ? " with their name" : " (no name: the map's text could not be copied)")}");
                return m;
            }
            catch (Exception e) { MapOops("making a marker", e); if (m != null) Scrap(m); _markers.Remove(id); return null; }
        }

        /// <summary>
        /// A copy must only be looked at: the map's own scripts on it (hover, selection, icon set-up) would work on a
        /// thing the map does not know, and its colliders would catch the map's crosshair.
        /// </summary>
        private static void Tame(GameObject go)
        {
            try
            {
                var icons = go.GetComponentsInChildren<MapIcon>(true);
                for (int i = 0; icons != null && i < icons.Length; i++) if (icons[i] != null) icons[i].enabled = false;
            }
            catch { }
            try
            {
                var cols = go.GetComponentsInChildren<Collider>(true);
                for (int i = 0; cols != null && i < cols.Length; i++) if (cols[i] != null) cols[i].enabled = false;
            }
            catch { }
        }

        private static void Show(Marker m, bool on)
        {
            try { if (m.Icon != null && m.Icon.activeSelf != on) m.Icon.SetActive(on); } catch { }
            try { if (m.LabelGo != null && m.LabelGo.activeSelf != on) m.LabelGo.SetActive(on); } catch { }
        }

        private static bool Place(Marker m, Panel_Map map, string region, Transform playerIcon, byte id, Vector3 world)
        {
            try
            {
                var mp = map.WorldPositionToMapPosition(region, world);
                var t = m.Icon.transform;
                var own = playerIcon.localPosition;
                if (_worldSpace) t.position = new Vector3(mp.x, mp.y, playerIcon.position.z);
                else t.localPosition = new Vector3(mp.x, mp.y, own.z);
                t.localScale = playerIcon.localScale;     // the game sizes its marker with the zoom
                try
                {
                    float yaw = 0f; var root = RootOf(id); if (root != null) yaw = root.eulerAngles.y;
                    t.localRotation = map.WorldRotationToMapRotation(region, Quaternion.Euler(0f, yaw, 0f));
                }
                catch { }
                if (m.LabelGo != null)
                {
                    var lt = m.LabelGo.transform; var at = t.localPosition; float s = Mathf.Max(0.2f, t.localScale.y);
                    lt.localPosition = new Vector3(at.x, at.y - 26f * s, at.z);
                    lt.localRotation = Quaternion.identity;
                    string name = NameText(id);
                    if (m.Label != null && m.Name != name) { m.Name = name; m.Label.text = name; }
                }
                Show(m, true);
                return true;
            }
            catch (Exception e) { MapOops("placing a marker", e); Show(m, false); return false; }
        }

        private static void Scrap(Marker m)
        {
            try { if (m.Icon != null) UnityEngine.Object.Destroy(m.Icon); } catch { }
            try { if (m.LabelGo != null) UnityEngine.Object.Destroy(m.LabelGo); } catch { }
            m.Icon = null; m.LabelGo = null; m.Label = null;
        }

        // ---- the line for friends who cannot be marked: a copy of the map's "last updated" line, one row lower ----
        private static void Info(Panel_Map map, string text)
        {
            try
            {
                if (string.IsNullOrEmpty(text)) { if (_infoGo != null && _infoGo.activeSelf) _infoGo.SetActive(false); _infoText = null; return; }
                bool alive = false;
                try { alive = _infoGo != null && _infoLabel != null; } catch { }
                if (!alive)
                {
                    var src = map.m_LastUpdatedLabel;
                    if (src == null) return;
                    _infoGo = UnityEngine.Object.Instantiate(src.gameObject, src.transform.parent);
                    _infoGo.name = "TLDCoop_MapFriendsLine";
                    _infoLabel = _infoGo.GetComponent<UILabel>();
                    if (_infoLabel == null) { UnityEngine.Object.Destroy(_infoGo); _infoGo = null; return; }
                    // a copy anchored like the original would sit exactly on it: let go of the anchors, then move it down
                    try
                    {
                        if (_infoLabel.leftAnchor != null) _infoLabel.leftAnchor.target = null;
                        if (_infoLabel.rightAnchor != null) _infoLabel.rightAnchor.target = null;
                        if (_infoLabel.topAnchor != null) _infoLabel.topAnchor.target = null;
                        if (_infoLabel.bottomAnchor != null) _infoLabel.bottomAnchor.target = null;
                    }
                    catch { }
                    var p = src.transform.localPosition; int size = 20; try { size = Mathf.Clamp(src.fontSize, 12, 40); } catch { }
                    _infoGo.transform.localPosition = new Vector3(p.x, p.y - size * 1.5f, p.z);
                    _infoText = null;
                }
                if (!_infoGo.activeSelf) _infoGo.SetActive(true);
                if (_infoText != text) { _infoText = text; _infoLabel.text = text; }
            }
            catch (Exception e) { MapOops("the line of friends on the map", e); }
        }

        internal static void MapClose(string why)
        {
            if (!_mapOpen && _markers.Count == 0 && _infoGo == null) return;
            _mapOpen = false;
            foreach (var m in _markers.Values) Scrap(m);
            _markers.Clear(); MarkersNow = 0;
            try { if (_infoGo != null) UnityEngine.Object.Destroy(_infoGo); } catch { }
            _infoGo = null; _infoLabel = null; _infoText = null;
            MapLast = "closed (" + why + ")";
        }

        /// <summary>What the map would show right now, without opening it (the test command "pres map").</summary>
        internal static string MapPreview(string scene)
        {
            var sb = new System.Text.StringBuilder();
            Panel_Map map = null;
            try { map = InterfaceManager.GetPanel<Panel_Map>(); } catch { }
            if (map == null) return "no map panel";
            string region = null;
            try { region = _mapOpen ? RegionShown(map) : map.GetMapNameOfCurrentScene(); } catch (Exception e) { sb.Append("region: ").Append(e.Message).Append("; "); }
            sb.Append("region=").Append(region ?? "-").Append(" open=").Append(_mapOpen);
            CollectFriends(scene);
            foreach (var f in _friendsNow)
            {
                sb.Append(" | ").Append(NameOf(f.Id)).Append(" in ").Append(f.Scene);
                if (region != null && OnThisMap(map, f.Scene, region))
                {
                    try { var mp = map.WorldPositionToMapPosition(region, f.Pos); sb.Append(FormattableString.Invariant($" -> marker at map {mp.x:0.0},{mp.y:0.0} (world {f.Pos.x:0},{f.Pos.z:0})")); }
                    catch (Exception e) { sb.Append(" -> marker, position failed: ").Append(e.Message); }
                }
                else sb.Append(" -> line: ").Append(Whereabouts(map, f.Scene, scene, region));
            }
            if (_friendsNow.Count == 0) sb.Append(" | no friends heard from");
            return sb.ToString();
        }

        internal static string MapLine()
            => $"on={MapOn}{(_mapBroken ? " (broken)" : "")} open={_mapOpen} opens={MapOpens} markers_now={MarkersNow} markers_made={MarkersMade} errors={MapErrors} calib={MapCalib} region_by_list={_regionByIndex} last={MapLast}";
    }
}
