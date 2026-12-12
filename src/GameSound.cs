using System;
using System.Collections.Generic;
using System.Reflection;
using Il2Cpp;
using UnityEngine;

namespace TLDCoop
{
    /// <summary>
    /// The game's own sounds (Wwise events) played at a place in the world: a friend's shot, a struggle, a step.
    /// Every sound plays on a small object of its own kind ("emitter") that is moved to where the sound comes from, so
    /// the game's 3D sound makes it come from there (louder when closer, from the left or the right).
    ///
    /// Event names are the game's own, as listed in Il2CppAK.EVENTS (e.g. "PLAY_RIFLEFIRE"); case does not matter.
    /// They are played by name (GameAudioManager.Play3DSound(string, GameObject)), with the Wwise id worked out from
    /// the name as a fallback. Both are looked up by reflection, like the whistle does: a third Play3DSound takes a
    /// Wwise type from an assembly this mod is not built against, and a direct call would not compile next to it.
    /// Nothing here throws: a sound that cannot be played answers 0, and the reason is logged once per event.
    /// </summary>
    internal static class GameSound
    {
        private static Func<uint, GameObject, uint> _byId;
        private static Func<string, GameObject, uint> _byName;
        private static Action<uint, float, GameObject> _rtpc;
        private static Action<string, GameObject> _material;
        private static bool _lookedUp;
        private static readonly HashSet<string> _said = new();
        private static readonly Dictionary<string, GameObject> _emitters = new();

        internal static int Played, Failed;
        internal static string Last = "-";

        private static void LookUp()
        {
            if (_lookedUp) return;
            _lookedUp = true;
            const BindingFlags flags = BindingFlags.Public | BindingFlags.Static;
            try
            {
                var m = typeof(GameAudioManager).GetMethod(nameof(GameAudioManager.Play3DSound), flags, null, new[] { typeof(uint), typeof(GameObject) }, null);
                if (m != null) _byId = (Func<uint, GameObject, uint>)Delegate.CreateDelegate(typeof(Func<uint, GameObject, uint>), m);
            }
            catch (Exception e) { CoopMod.Log("Sounds: Play3DSound(number, object) could not be reached: " + e.Message); }
            try
            {
                var m = typeof(GameAudioManager).GetMethod(nameof(GameAudioManager.Play3DSound), flags, null, new[] { typeof(string), typeof(GameObject) }, null);
                if (m != null) _byName = (Func<string, GameObject, uint>)Delegate.CreateDelegate(typeof(Func<string, GameObject, uint>), m);
            }
            catch (Exception e) { CoopMod.Log("Sounds: Play3DSound(name, object) could not be reached: " + e.Message); }
            try
            {
                var m = typeof(GameAudioManager).GetMethod(nameof(GameAudioManager.SetRTPCValue), flags, null, new[] { typeof(uint), typeof(float), typeof(GameObject) }, null);
                if (m != null) _rtpc = (Action<uint, float, GameObject>)Delegate.CreateDelegate(typeof(Action<uint, float, GameObject>), m);
            }
            catch { }
            try
            {
                var m = typeof(GameAudioManager).GetMethod(nameof(GameAudioManager.SetMaterialSwitch), flags, null, new[] { typeof(string), typeof(GameObject) }, null);
                if (m != null) _material = (Action<string, GameObject>)Delegate.CreateDelegate(typeof(Action<string, GameObject>), m);
            }
            catch { }
        }

        /// <summary>The Wwise id of an event name: FNV-1 (32 bit) of the name in lower case, as Wwise makes it.</summary>
        internal static uint Id(string name)
        {
            uint h = 2166136261u;
            foreach (char ch in (name ?? "").ToLowerInvariant()) { h *= 16777619u; h ^= (byte)ch; }
            return h;
        }

        /// <summary>
        /// The emitter for one kind of sound from one source (key, e.g. "shot:2" for player 2's shots), moved to pos.
        /// Kept across frames (a scene change takes it away; then a new one is made). Null if none can be made.
        /// </summary>
        internal static GameObject Emitter(string key, Vector3 pos)
        {
            _emitters.TryGetValue(key, out var go);
            bool alive = false;
            try { alive = go != null && go.transform != null; } catch { }
            if (!alive)
            {
                try { go = new GameObject("TLDCoop_Sound_" + key); _emitters[key] = go; }
                catch { return null; }
            }
            try { go.transform.position = pos; } catch { }
            return go;
        }

        /// <summary>Play the event at pos on the emitter of key. Answers the game's playing id (0 = not played).</summary>
        internal static uint PlayAt(string key, string eventName, Vector3 pos)
        {
            var go = Emitter(key, pos);
            return go == null ? 0u : Play(eventName, go);
        }

        /// <summary>Play the event on that object (it carries the sound with it while it moves). 0 = not played.</summary>
        internal static uint Play(string eventName, GameObject go)
        {
            if (string.IsNullOrEmpty(eventName) || go == null) return 0;
            LookUp();
            uint playing = 0;
            try { if (_byName != null) playing = _byName(eventName, go); }
            catch (Exception e) { if (_said.Add("name " + eventName)) CoopMod.Log($"Sounds: {eventName} by name: {e.Message}"); }
            if (playing == 0)
            {
                try { if (_byId != null) playing = _byId(Id(eventName), go); }
                catch (Exception e) { if (_said.Add("id " + eventName)) CoopMod.Log($"Sounds: {eventName} by id: {e.Message}"); }
            }
            if (playing != 0) { Played++; Last = eventName; }
            else { Failed++; if (_said.Add("none " + eventName)) CoopMod.Log($"Sounds: {eventName} did not play (unknown event, or nothing to play it with); said once"); }
            return playing;
        }

        /// <summary>Stop a playing sound (fade in milliseconds).</summary>
        internal static void Stop(uint playingId, int fadeMs = 200)
        {
            if (playingId == 0) return;
            try { GameAudioManager.StopPlayingID(ref playingId, fadeMs); } catch { }
        }

        /// <summary>Set a Wwise game parameter (RTPC, by name) on the emitter; false if it could not be set.</summary>
        internal static bool Rtpc(string name, float value, GameObject go)
        {
            LookUp();
            if (_rtpc == null || go == null) return false;
            try { _rtpc(Id(name), value, go); return true; } catch { return false; }
        }

        /// <summary>The game's surface switch (e.g. "Snow", "Wood") on the emitter, for steps; false if it could not be set.</summary>
        internal static bool Surface(string tag, GameObject go)
        {
            LookUp();
            if (_material == null || go == null || string.IsNullOrEmpty(tag)) return false;
            try { _material(tag, go); return true; } catch { return false; }
        }

        internal static string StateText => $"played={Played} failed={Failed} last={Last} emitters={_emitters.Count}";
    }
}
