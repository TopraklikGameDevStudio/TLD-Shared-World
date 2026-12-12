using System;
using System.Collections.Generic;
using UnityEngine;

namespace TLDCoop
{
    /// <summary>
    /// Raises CoopEvents.PlayerInWorld: when a friend's first player state with a scene arrives, and every time their
    /// scene changes. Modules use it to send that friend the live state of a scene the moment they are in it (a state
    /// sent earlier, while they were still loading, would have been lost). Runs on every game, host and clients,
    /// four times a second, from what RemotePlayers already knows; it changes nothing in the game.
    /// </summary>
    internal static class PlayerWatch
    {
        private static readonly Dictionary<byte, string> _scene = new();
        private static float _next;
        internal static int Raised;
        internal static string Last = "-";

        internal static void Install(CoopMod mod)
        {
            mod.Net.OnRemoteLeft += id => _scene.Remove(id);
            mod.Net.OnStopped += () => _scene.Clear();
            CoopMod.AddTick("Player watch", _ => Tick(mod));
            TestHarness.AddState("player_watch", () => $"raised={Raised} last={Last} known={_scene.Count}");
        }

        private static void Tick(CoopMod mod)
        {
            float now = Time.realtimeSinceStartup;
            if (now < _next || mod.Net.Mode == NetMode.Off) return;
            _next = now + 0.25f;
            foreach (var p in mod.Players.Snapshot())
            {
                if (!p.HasState || string.IsNullOrEmpty(p.Scene) || p.Age > 10f) continue;
                if (_scene.TryGetValue(p.Id, out var was) && was == p.Scene) continue;
                _scene[p.Id] = p.Scene;
                Raised++; Last = $"player {p.Id} in {p.Scene}";
                CoopEvents.RaisePlayerInWorld(p.Id, p.Scene);
            }
        }
    }
}
