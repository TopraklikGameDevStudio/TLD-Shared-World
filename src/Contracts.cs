using System;
using UnityEngine;

namespace TLDCoop
{
    // =====================================================================================================
    // 0.15: the few things the work packages share with each other. Each is a plain number or an empty hook
    // here; the package that owns it fills it in (see the comments), the others only call it. Nothing in here
    // touches the game, so every package compiles and runs on its own even before the owner's code is merged.
    // =====================================================================================================

    /// <summary>
    /// What a player is doing right now (beyond walking, crouching, sleeping and lying downed), sent with the player's
    /// state 20 times a second and shown by the friend's figure (WP1 owns this list, the detection and the poses).
    /// The numbers are part of the protocol: never change one, only add new ones at the end.
    /// The "arg" sent with it says more (weapon or animal kind, see below); 0 = nothing more.
    /// </summary>
    internal enum ActivityKind : byte
    {
        None = 0,
        Harvest = 1,     // harvesting a carcass (meat, hide, guts, quartering)
        BreakDown = 2,   // breaking down furniture, crates, branches ...
        Craft = 3,       // crafting (inventory or workbench)
        Repair = 4,      // repairing, sharpening, cleaning a gun, sewing: maintenance with a progress bar
        Read = 5,        // reading a research book
        Cook = 6,        // putting food or water on a fire or stove, taking it off
        FeedFire = 7,    // adding fuel to a fire
        StartFire = 8,   // starting a fire
        Fish = 9,        // ice fishing (arg 1 = a fish on the line)
        EatDrink = 10,   // eating or drinking
        Aim = 11,        // aiming (arg = WeaponArg)
        Struggle = 12,   // in a struggle with an animal (arg = AnimalArg)
        Climb = 13,      // on a climbing rope
        Map = 14,        // mapping with charcoal
        Place = 15,      // placing an item in the world
        Search = 16,     // searching a container
        Build = 17,      // building or taking down a snow shelter, a rock cache ...
        Revive = 18,     // kneeling at a downed friend, lifting them (set by WP6 through ActivityApi.SetLocal)
        Spray = 19,      // spray painting a mark
        Carry = 20,      // carrying something big (travois)
        Use = 21,        // anything else with a progress bar
        Wave = 22,       // a gesture (a key, if WP1 adds one)
        Sit = 23,        // on a seat (arg 0 = in a vehicle, 2 = another seat) or in a snow shelter (arg 1) (0.15, WP1 detects it)
    }

    /// <summary>The arg of ActivityKind.Aim and of shot effects: what is held.</summary>
    internal static class WeaponArg
    {
        public const byte None = 0, Rifle = 1, Revolver = 2, Bow = 3, FlareGun = 4, Stone = 5, Spear = 6, NoiseMaker = 7, Thrown = 8,
                          Shotgun = 9; // game 2.60 only (GunType value 4 there: compare the number, the name does not exist on 2.55)
    }

    /// <summary>The arg of ActivityKind.Struggle and of struggle effects: which animal.</summary>
    internal static class AnimalArg
    {
        public const byte None = 0, Wolf = 1, Bear = 2, Moose = 3, Cougar = 4, Other = 9;
    }

    /// <summary>The local player's activity as other modules know it better than any detection could (WP1 fills SetLocal in).</summary>
    internal static class ActivityApi
    {
        /// <summary>
        /// Say what the local player is doing for the next `seconds` (real time); ActivityKind.None ends it early.
        /// Wins over the automatic detection while it lasts. Call it again to keep it going (e.g. every second).
        /// </summary>
        internal static Action<ActivityKind, byte, float> SetLocal = (kind, arg, seconds) => { };
        /// <summary>What the local player is doing as sent to the friends now (WP1 fills it in).</summary>
        internal static Func<ActivityKind> Local = () => ActivityKind.None;
        /// <summary>What a friend is doing as last heard (WP1 fills it in).</summary>
        internal static Func<byte, ActivityKind> Of = id => ActivityKind.None;
    }

    /// <summary>Short movements of a friend's figure that are not a state: a gun's kick, a throw, a flinch (WP1 fills Pulse in).</summary>
    internal static class FigureEvents
    {
        public const byte Recoil = 1, Throw = 2, Flinch = 3, Wave = 4, Nod = 5;
        /// <summary>Play that movement once on player id's figure (if it is drawn here). Never throws.</summary>
        internal static Action<byte, byte> Pulse = (id, kind) => { };
    }

    /// <summary>Things that happen in the world that more than one module cares about (raised by the module named, heard by anyone).</summary>
    internal static class CoopEvents
    {
        /// <summary>
        /// A player is in the world in that scene now: raised (on every game, host and clients) when a friend's first
        /// player state with a scene arrives, and every time their scene changes (PlayerWatch.cs raises it).
        /// The moment to send that friend the LIVE state of that scene (what region hand-over does not carry).
        /// </summary>
        internal static event Action<byte, string> PlayerInWorld;
        internal static void RaisePlayerInWorld(byte id, string scene)
        {
            var h = PlayerInWorld;
            if (h == null) return;
            foreach (Action<byte, string> one in h.GetInvocationList())
            {
                try { one(id, scene); } catch (Exception e) { CoopMod.Log("Player-in-world listener: " + e.Message); }
            }
        }

        /// <summary>
        /// Is the local player busy with something that must not be interrupted (a job, a struggle, down, ...)?
        /// The default asks the activity (wp1) and the downed state; a module may only read it.
        /// </summary>
        internal static Func<bool> LocalBusy = () =>
        {
            // (0.15 integration, as wp1 and wp8 asked) only what must not be interrupted: a job with a progress bar, a struggle,
            // a rope, reviving, or the clock running fast for a job (WorkTime). Aiming, waving, sitting, carrying, placing,
            // searching, mapping, spraying and an open cooking or fire panel are not "busy" (panels have their own checks).
            try
            {
                switch (ActivityApi.Local())
                {
                    case ActivityKind.Harvest: case ActivityKind.BreakDown: case ActivityKind.Craft: case ActivityKind.Repair:
                    case ActivityKind.Read: case ActivityKind.StartFire: case ActivityKind.Fish: case ActivityKind.EatDrink:
                    case ActivityKind.Struggle: case ActivityKind.Climb: case ActivityKind.Build: case ActivityKind.Revive: case ActivityKind.Use:
                        return true;
                }
            }
            catch { }
            try { if (WorkTime.Instance != null && WorkTime.Instance.JobOn) return true; } catch { }
            try { if (DownedSync.Instance != null && DownedSync.Instance.LocalDowned) return true; } catch { }
            return false;
        };

        /// <summary>
        /// WP2 raises it when a friend's shot or throw is heard here: shooter id, where it was fired from, which way, WeaponArg.
        /// WP10 listens (animals that heard it react as they would to this player's own shot).
        /// </summary>
        internal static event Action<byte, Vector3, Vector3, byte> RemoteShot;
        internal static void RaiseRemoteShot(byte shooter, Vector3 from, Vector3 dir, byte weapon)
        {
            var h = RemoteShot;
            if (h == null) return;
            foreach (Action<byte, Vector3, Vector3, byte> one in h.GetInvocationList())
            {
                try { one(shooter, from, dir, weapon); } catch (Exception e) { CoopMod.Log("Remote shot listener: " + e.Message); }
            }
        }
    }
}
