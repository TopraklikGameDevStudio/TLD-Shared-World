using System;
using System.Globalization;
using Il2Cpp;
using UnityEngine;

namespace TLDCoop
{
    /// <summary>The test commands and state lines of Presence (test mode only: run from the owner's test scripts).</summary>
    internal static partial class Presence
    {
        // (integration: "presence" is the built-in PauseSync command (presence active|away|auto), which always wins: this one is "pres")
        private const string Usage = "usage: pres | pres steps on|off|event <NAME>|range <m> | pres step [dist] | pres prints on|off | pres breath on|off"
            + " | pres names on|off|hover|hud|state <0-4> | pres look | pres map [open|close|on|off] | pres fake <dist> [walk|run|sneak|stand|down] | pres fake off";

        private static void RegisterCommands()
        {
            TestHarness.Register("pres", Command);
            TestHarness.AddState("presence", StateLine);
            TestHarness.AddState("presence_steps", StepsLine);
            TestHarness.AddState("presence_names", NamesLine);
            TestHarness.AddState("presence_map", MapLine);
            TestHarness.AddState("presence_friends", WalkersLine);
        }

        private static bool OnOff(string s, out bool on)
        {
            on = s == "on" || s == "1" || s == "true";
            return on || s == "off" || s == "0" || s == "false";
        }

        private static TestHarness.Res Command(string[] a)
        {
            string what = a.Length > 0 ? a[0].ToLowerInvariant() : "";
            string arg = a.Length > 1 ? a[1].ToLowerInvariant() : "";
            switch (what)
            {
                case "":
                    return TestHarness.Ok($"{StateLine()} || steps: {StepsLine()} || names: {NamesLine()} || map: {MapLine()} || friends: {WalkersLine()}");
                case "steps":
                {
                    if (OnOff(arg, out bool on)) { StepsOn = on; return TestHarness.Ok("friends' steps " + (on ? "on" : "off")); }
                    if (arg == "event" && a.Length > 2) { StepEvent = a[2].ToUpperInvariant(); _said.Remove("step fallback"); return TestHarness.Ok("step event is now " + StepEvent); }
                    if (arg == "range" && a.Length > 2 && float.TryParse(a[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var r)) { StepRange = Mathf.Clamp(r, 2f, 80f); return TestHarness.Ok("steps are played up to " + F(StepRange) + " m (running)"); }
                    return TestHarness.Ok(StepsLine());
                }
                case "step":
                {
                    // one step sound now, dist metres in front of the player: is the event there, does it come from that place?
                    var me = GameManager.GetPlayerTransform();
                    if (me == null) return TestHarness.Fail("no player");
                    float d = a.Length > 1 && float.TryParse(a[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? Mathf.Clamp(v, 0.5f, 60f) : 4f;
                    var p = me.position + me.forward * d;
                    string scene = CoopMod.CurrentScene();
                    string tag = a.Length > 2 ? a[2] : SurfaceAt(p, Outdoor(scene));
                    var go = GameSound.Emitter("step:test", p);
                    bool sw = GameSound.Surface(tag, go);
                    uint id = GameSound.Play(StepEvent, go);
                    return id != 0 ? TestHarness.Ok($"{StepEvent} playing id {id} at {F(d)} m ahead, ground '{tag}' (switch set: {sw})") : TestHarness.Fail($"{StepEvent} did not play (ground '{tag}')");
                }
                case "prints":
                    if (!OnOff(arg, out bool pon)) return TestHarness.Fail(Usage);
                    PrintsOn = pon; if (pon) _printsBroken = false;
                    return TestHarness.Ok("friends' footprints " + (pon ? "on" : "off"));
                case "breath":
                    if (!OnOff(arg, out bool bon)) return TestHarness.Fail(Usage);
                    BreathOn = bon; if (bon) _breathBroken = false; else foreach (var w in _walkers.Values) HideBreath(w);
                    return TestHarness.Ok("friends' breath " + (bon ? "on" : "off"));
                case "names":
                {
                    if (OnOff(arg, out bool non)) { NamesOn = non; if (!non) NameClear(); return TestHarness.Ok("names " + (non ? "on" : "off")); }
                    if (arg == "hover") { NameMode = "hover"; _hoverBroken = false; return TestHarness.Ok("names use the game's hover text"); }
                    if (arg == "hud") { NameClear(); NameMode = "hud"; return TestHarness.Ok("names are a short line on the HUD"); }
                    if (arg == "state" && a.Length > 2 && int.TryParse(a[2], out var st) && st >= 0 && st <= 4) { HoverState = st; return TestHarness.Ok("hover text state " + (HoverTextState)st); }
                    return TestHarness.Ok(NamesLine());
                }
                case "look":
                {
                    byte id = LookedAt(out float dist);
                    return id == 255 ? TestHarness.Ok("the crosshair is on no friend; " + NamesLine())
                                     : TestHarness.Ok($"the crosshair is on {NameText(id)} (player {id}) at {F(dist)} m; {NamesLine()}");
                }
                case "map":
                {
                    string scene = CoopMod.CurrentScene();
                    if (OnOff(arg, out bool mon)) { MapOn = mon; if (mon) { _mapBroken = false; MapErrors = 0; } else MapClose("switched off"); return TestHarness.Ok("friends on the map " + (mon ? "on" : "off")); }
                    if (arg == "open" || arg == "close")
                    {
                        if (arg == "open") { string no = TestHarness.GuardBlocked(); if (no != null) return TestHarness.Fail(no); }
                        try { var map = InterfaceManager.GetPanel<Panel_Map>(); if (map == null) return TestHarness.Fail("no map panel"); map.Enable(arg == "open"); }
                        catch (Exception e) { return TestHarness.Fail("the map: " + e.Message); }
                        return TestHarness.Later(1.5f, () => TestHarness.Ok(MapPreview(scene) + " || " + MapLine()));
                    }
                    return TestHarness.Ok(MapPreview(scene) + " || " + MapLine());
                }
                case "fake":
                {
                    // the preview figure of the "figure" command as a friend who walks past: steps, name, breath, map marker without a second game
                    var pl = _mod.Players;
                    if (arg == "off") { bool was = pl.PreviewOff(); _previewRoot = null; _nextIds = 0f; return TestHarness.Ok(was ? "the fake friend is gone" : "there was none"); }
                    float d = float.TryParse(arg, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? Mathf.Clamp(v, 1f, 60f) : 6f;
                    string pose = a.Length > 2 ? a[2].ToLowerInvariant() : "walk";
                    string no = pl.PreviewShow(d);
                    if (no != null) return TestHarness.Fail(no);
                    no = pl.PreviewPose(new[] { pose });
                    if (no != null) return TestHarness.Fail(no);
                    _nextIds = 0f; _nextPreviewLook = 0f;
                    int seen0 = StepsSeen, played0 = StepsPlayed, failed0 = StepsFailed, prints0 = PrintsMade, puffs0 = Breaths;
                    bool moving = pose == "walk" || pose == "run" || pose == "sneak";
                    return TestHarness.Later(5f, () =>
                    {
                        string res = $"fake friend {pose} at {F(d)} m for 5 s: steps seen +{StepsSeen - seen0}, sounds +{StepsPlayed - played0} (failed +{StepsFailed - failed0}, too far {StepsFar}),"
                                   + $" prints +{PrintsMade - prints0}, breath puffs +{Breaths - puffs0}; {WalkersLine()}";
                        if (!moving) return TestHarness.Ok(res);
                        if (StepsSeen - seen0 < 3) return TestHarness.Fail("the figure's steps were not counted: " + res);
                        if (StepsOn && StepsPlayed == played0 && StepsFailed > failed0) return TestHarness.Fail("the step sound did not play: " + res);
                        return TestHarness.Ok(res);
                    });
                }
            }
            return TestHarness.Fail(Usage);
        }
    }
}
