using System;
using System.Collections.Generic;
using System.Reflection;
using Il2Cpp;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;
using Il2CppTLD.IntBackedUnit;
using UnityEngine;

namespace TLDCoop
{
    /// <summary>
    /// Game 2.60 content ("Iron Road": the steam train, the shotgun, the whale-oil heater, the island exchange box) in a
    /// mod that is built against 2.60 but must also load on 2.55. None of these types exist on 2.55, and a method that
    /// names a missing type or member fails to load there as a whole, so nothing here names them in code: every type and
    /// member is looked up BY NAME at run time (cached), and every helper answers null / false / 0 when it is not there
    /// (2.55, or a later build that renamed it). A missing member is logged once ("2.60 content: ...").
    ///
    /// For other packages (all safe to call on both game versions, none of them throws):
    ///   shotgun: IsShotgun, WeaponArgOf, ShotgunFireEvent, ShotgunPelletHits, ShotgunDamagePercent, LocalShooterSpread
    ///   fires a heater or the train's boiler drives (FireSync must leave them alone): IsDrivenFire
    ///   containers: TrainOfContainer (the train's cupboard, keyed by the train), IsBoatStowage (global container)
    ///   the train: InTrainCab, TryExitTrain
    /// </summary>
    internal static class Compat260
    {
        private const BindingFlags Decl = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

        // ======================================================================== shotgun (wp2, FriendlyFire, wp10)

        /// <summary>GunType value of the shotgun on 2.60 (Revolver 0, Rifle 1, FlareGun 2, Camera 3, Shotgun 4). 2.55 has no 4.</summary>
        internal const int ShotgunGunType = 4;
        /// <summary>The game's own Wwise events of the shotgun (2.60 banks only; on 2.55 they simply do not play).</summary>
        internal const string ShotgunFireEvent = "PLAY_SHOTGUNFIRE", ShotgunDryFireEvent = "PLAY_SHOTGUNDRYFIRE",
                              ShotgunCasingEvent = "PLAY_SHOTGUNSHELLCASINGDROPPED", ShotgunReloadOpenEvent = "PLAY_FPH_SHOTGUN_RELOAD_OPEN",
                              ShotgunReloadCloseEvent = "PLAY_FPH_SHOTGUN_RELOAD_CLOSE";
        /// <summary>Fallbacks when the weapon's own numbers cannot be read: pellets per buckshot shell, cone (degrees, full deviation), reach (m).</summary>
        internal const int ShotgunPelletsDefault = 8;
        internal const float ShotgunSpreadDefault = 3f, ShotgunRange = 45f;

        /// <summary>Is this gun the 2.60 shotgun? Compared by number: GunType.Shotgun does not exist on 2.55.</summary>
        internal static bool IsShotgun(GunItem g)
        {
            try { return g != null && (int)g.m_GunType == ShotgunGunType; } catch { return false; }
        }

        /// <summary>The WeaponArg (Contracts.cs) of a gun: what a friend's figure, sounds and shot effects should show.</summary>
        internal static byte WeaponArgOf(GunItem g)
        {
            if (g == null) return WeaponArg.None;
            int t;
            try { t = (int)g.m_GunType; } catch { return WeaponArg.None; }
            if (t == (int)GunType.Revolver) return WeaponArg.Revolver;
            if (t == (int)GunType.Rifle) return WeaponArg.Rifle;
            if (t == (int)GunType.FlareGun) return WeaponArg.FlareGun;
            if (t == ShotgunGunType) return WeaponArg.Shotgun;
            return WeaponArg.None; // the camera (3) is a "gun" too: no shot
        }

        /// <summary>
        /// Pellets and cone of the weapon in the local player's hands, as the game fires it (vp_FPSShooter.ProjectileCount /
        /// ProjectileSpread, present on both versions). A slug shell may report 1 pellet. False when no shooter is out.
        /// </summary>
        internal static bool LocalShooterSpread(out int pellets, out float spreadDeg)
        {
            pellets = 0; spreadDeg = 0f;
            try
            {
                var cam = GameManager.GetVpFPSCamera();
                var sh = cam != null ? cam.CurrentShooter : null;
                if (sh == null) return false;
                pellets = sh.ProjectileCount; spreadDeg = sh.ProjectileSpread;
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// How many of a shotgun's pellets fired from o along d would go through a body standing (or lying) at feet:
        /// the pellets are laid out evenly over the cone (a sunflower pattern, so the answer does not jump from shot to shot),
        /// each tested against the same simple body shape FriendlyFire uses (capsule of 0.32 m; lying along its facing).
        /// nearestT = distance to the first pellet hit, head = a pellet hit the head. Walls are NOT tested (the caller does one ray).
        /// </summary>
        internal static int ShotgunPelletHits(Vector3 o, Vector3 d, Vector3 feet, float yaw, bool crouch, bool lying,
                                              int pellets, float spreadDeg, out float nearestT, out bool head)
        {
            nearestT = float.MaxValue; head = false;
            if (pellets <= 0) pellets = ShotgunPelletsDefault;
            if (spreadDeg <= 0f) spreadDeg = ShotgunSpreadDefault;
            pellets = Mathf.Clamp(pellets, 1, 32);
            d = d.sqrMagnitude > 1e-6f ? d.normalized : Vector3.forward;
            // two directions square to d, to tilt each pellet within the cone
            var side = Vector3.Cross(d, Vector3.up); if (side.sqrMagnitude < 1e-4f) side = Vector3.Cross(d, Vector3.right);
            side.Normalize(); var up = Vector3.Cross(side, d);
            int hits = 0;
            for (int i = 0; i < pellets; i++)
            {
                float r = pellets == 1 ? 0f : spreadDeg * Mathf.Sqrt((i + 0.5f) / pellets); // degrees off the aim
                float a = i * 2.39996323f;                                                  // golden angle, radians
                float tilt = Mathf.Tan(r * Mathf.Deg2Rad);
                var dir = (d + (side * Mathf.Cos(a) + up * Mathf.Sin(a)) * tilt).normalized;
                if (!PelletHitsBody(o, dir, ShotgunRange, feet, yaw, crouch, lying, out float t, out bool h)) continue;
                hits++;
                if (t < nearestT) nearestT = t;
                head |= h;
            }
            return hits;
        }

        /// <summary>
        /// A suggestion for friendly fire (the owner of FriendlyFire decides): condition % lost from hits of pellets at
        /// dist metres. 12 % a pellet up close, falling off linearly to a third of that at the end of the reach.
        /// </summary>
        internal static float ShotgunDamagePercent(int hits, float dist)
        {
            if (hits <= 0) return 0f;
            float fall = Mathf.Lerp(1f, 0.33f, Mathf.Clamp01(dist / ShotgunRange));
            return Mathf.Clamp(hits * 12f * fall, 0f, 100f);
        }

        // the same body shape as FriendlyFire.HitBody (copied, not called: that file belongs to another package)
        private static bool PelletHitsBody(Vector3 o, Vector3 d, float range, Vector3 feet, float yaw, bool crouch, bool lying, out float t, out bool head)
        {
            const float r = 0.32f;
            Vector3 a, b;
            if (lying)
            {
                float yr = yaw * Mathf.Deg2Rad; var along = new Vector3(Mathf.Sin(yr), 0f, Mathf.Cos(yr));
                a = feet + Vector3.up * 0.25f - along * 0.8f; b = feet + Vector3.up * 0.25f + along * 0.8f;
            }
            else { a = feet + Vector3.up * 0.3f; b = feet + Vector3.up * (crouch ? 1.0f : 1.5f); }
            Vector3 v = b - a, w0 = o - a;
            float A = Vector3.Dot(d, d), B = Vector3.Dot(d, v), C = Vector3.Dot(v, v), D = Vector3.Dot(d, w0), E = Vector3.Dot(v, w0);
            float den = A * C - B * B;
            float s = den > 1e-6f ? Mathf.Clamp01((A * E - B * D) / den) : 0f;
            t = (B * s - D) / A;
            if (t < 0f) t = 0f;
            s = C > 1e-6f ? Mathf.Clamp01(Vector3.Dot(o + d * t - a, v) / C) : 0f;
            float dist = Vector3.Distance(o + d * t, a + v * s);
            head = false;
            if (t > range || dist > r) return false;
            if (!lying) head = (o + d * t).y > feet.y + (crouch ? 0.85f : 1.45f);
            return true;
        }

        // ======================================================================== the reflection core

        private static readonly HashSet<string> _said = new();
        /// <summary>Lookups that found nothing, and calls that threw (for the state dump).</summary>
        internal static int Misses, Errors;
        internal static string LastError = "-";

        /// <summary>Log a line once per key (a missing member is not news the second time).</summary>
        internal static void Once(string key, string text)
        {
            if (_said.Count < 300 && _said.Add(key)) CoopMod.Log("2.60 content: " + text);
        }

        private static readonly Dictionary<string, Type> _types = new();
        /// <summary>A game type by its full managed name (e.g. "Il2CppTLD.SteamTrain.SteamTrain"), or null (2.55).</summary>
        internal static Type T(string fullName)
        {
            if (string.IsNullOrEmpty(fullName)) return null;
            if (_types.TryGetValue(fullName, out var t)) return t;
            t = null;
            try
            {
                // first the game's own assembly (where GameManager lives), then whatever else is loaded (Curvy, ...)
                t = typeof(GameManager).Assembly.GetType(fullName, false);
                if (t == null)
                    foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        try { t = asm.GetType(fullName, false); } catch { t = null; }
                        if (t != null) break;
                    }
            }
            catch { t = null; }
            _types[fullName] = t;
            return t;
        }

        private static bool? _present;
        /// <summary>Is the 2.60 content in this game at all? (decided once: the steam train's class exists)</summary>
        internal static bool Present
        {
            get
            {
                if (_present == null)
                {
                    _present = T("Il2CppTLD.SteamTrain.SteamTrain") != null;
                    CoopMod.Log("2.60 content (Iron Road: train, shotgun, heater, exchange box): " + (_present == true ? "found, co-op rules on" : "not in this game version (only friends' train messages are decided and passed on)"));
                }
                return _present.Value;
            }
        }

        private static readonly Dictionary<(Type, string), PropertyInfo> _props = new();
        /// <summary>A property (a game field or property, as Il2CppInterop exposes both) by name; the most derived one wins.</summary>
        internal static PropertyInfo Prop(Type t, string name)
        {
            if (t == null || name == null) return null;
            var key = (t, name);
            if (_props.TryGetValue(key, out var p)) return p;
            p = null;
            try
            {
                // walk the classes one by one: a derived class that hides a base member of the same name (SteamTrain.Velocity
                // over TrainCar.Velocity) would make GetProperty(name) throw "ambiguous match"
                for (var x = t; x != null && p == null; x = x.BaseType) p = x.GetProperty(name, Decl);
            }
            catch { p = null; }
            _props[key] = p;
            if (p == null) { Misses++; Once("prop " + t.FullName + "." + name, $"{t.Name}.{name} not found"); }
            return p;
        }

        private static readonly Dictionary<(Type, string, int), MethodInfo> _methods = new();
        /// <summary>A method by name and number of parameters; the most derived one wins.</summary>
        internal static MethodInfo Method(Type t, string name, int argc)
        {
            if (t == null || name == null) return null;
            var key = (t, name, argc);
            if (_methods.TryGetValue(key, out var m)) return m;
            m = null;
            try
            {
                for (var x = t; x != null && m == null; x = x.BaseType)
                    foreach (var c in x.GetMethods(Decl))
                        if (c.Name == name && c.GetParameters().Length == argc && !c.IsGenericMethodDefinition) { m = c; break; }
            }
            catch { m = null; }
            _methods[key] = m;
            if (m == null) { Misses++; Once("method " + t.FullName + "." + name + "/" + argc, $"{t.Name}.{name}({argc} args) not found"); }
            return m;
        }

        private static void Err(string what, Exception e)
        {
            Errors++;
            var inner = e is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : e;
            LastError = what + ": " + inner.Message;
            Once("err " + what, LastError + " (said once)");
        }

        /// <summary>o's property name (instance), or null. Never throws.</summary>
        internal static object Get(object o, string name)
        {
            if (o == null) return null;
            var p = Prop(o.GetType(), name);
            if (p == null) return null;
            try { return p.GetValue(p.GetMethod != null && p.GetMethod.IsStatic ? null : o); }
            catch (Exception e) { Err("get " + name, e); return null; }
        }

        /// <summary>A static property of t, or null.</summary>
        internal static object GetStatic(Type t, string name)
        {
            var p = Prop(t, name);
            if (p == null) return null;
            try { return p.GetValue(null); }
            catch (Exception e) { Err("get static " + name, e); return null; }
        }

        /// <summary>Set o's property; false if it is not there or refused.</summary>
        internal static bool Set(object o, string name, object value)
        {
            if (o == null) return false;
            var p = Prop(o.GetType(), name);
            if (p == null || p.SetMethod == null) return false;
            try { p.SetValue(p.SetMethod.IsStatic ? null : o, value); return true; }
            catch (Exception e) { Err("set " + name, e); return false; }
        }

        /// <summary>Call o.name(args) (or a static method when o is a Type); null if absent or it threw.</summary>
        internal static object Call(object o, string name, params object[] args)
        {
            if (o == null) return null;
            args ??= Array.Empty<object>();
            var t = o as Type ?? o.GetType();
            var m = Method(t, name, args.Length);
            if (m == null) return null;
            try { return m.Invoke(m.IsStatic ? null : o, args); }
            catch (Exception e) { Err("call " + t.Name + "." + name, e); return null; }
        }

        /// <summary>Like Call, but tells whether the call happened (a void method answers null either way).</summary>
        internal static bool TryCall(object o, string name, out object result, params object[] args)
        {
            result = null;
            if (o == null) return false;
            args ??= Array.Empty<object>();
            var t = o as Type ?? o.GetType();
            var m = Method(t, name, args.Length);
            if (m == null) return false;
            try { result = m.Invoke(m.IsStatic ? null : o, args); return true; }
            catch (Exception e) { Err("call " + t.Name + "." + name, e); return false; }
        }

        internal static bool Bool(object v) => v is bool b && b;
        internal static float Float(object v) { try { return v == null ? 0f : Convert.ToSingle(v); } catch { return 0f; } }
        internal static int Int(object v) { try { return v == null ? 0 : Convert.ToInt32(v); } catch { return 0; } }

        /// <summary>A value of a 2.60-only enum by name (TrainStopReason.BufferStop ...), or null.</summary>
        internal static object Enum(Type enumType, string name)
        {
            if (enumType == null || !enumType.IsEnum) return null;
            try { return System.Enum.Parse(enumType, name); } catch { return null; }
        }

        /// <summary>A value of an enum from its number (for a property whose enum type the build does not know).</summary>
        internal static object EnumOf(Type enumType, int value)
        {
            if (enumType == null) return null;
            try { return enumType.IsEnum ? System.Enum.ToObject(enumType, value) : Convert.ChangeType(value, enumType); } catch { return null; }
        }

        private static MethodInfo _tryCast;
        private static readonly Dictionary<Type, MethodInfo> _casts = new();
        /// <summary>o seen as the game type t (Il2CppInterop's TryCast, checked by the game's own class), or null.</summary>
        internal static object As(object o, Type t)
        {
            if (o == null || t == null) return null;
            if (t.IsInstanceOfType(o)) return o;
            if (o is not Il2CppObjectBase b) return null;
            try
            {
                if (!_casts.TryGetValue(t, out var m))
                {
                    _tryCast ??= typeof(Il2CppObjectBase).GetMethod("TryCast", BindingFlags.Public | BindingFlags.Instance);
                    _casts[t] = m = _tryCast?.MakeGenericMethod(t);
                }
                return m?.Invoke(b, null);
            }
            catch { return null; }
        }

        /// <summary>Every active object of game type t in the loaded scenes (as t). Not for every frame: callers cache it.</summary>
        internal static List<object> FindAll(Type t)
        {
            var list = new List<object>();
            if (t == null) return list;
            try
            {
                var arr = UnityEngine.Object.FindObjectsOfType(Il2CppType.From(t));
                if (arr == null) return list;
                foreach (var o in arr) { var c = As(o, t); if (c != null) list.Add(c); }
            }
            catch (Exception e) { Err("find " + t.Name, e); }
            return list;
        }

        /// <summary>The first component of game type t on go or its parents, as t, or null.</summary>
        internal static object InParent(GameObject go, Type t)
        {
            if (go == null || t == null) return null;
            try
            {
                var c = go.GetComponentInParent(Il2CppType.From(t));
                return c != null ? As(c, t) : null;
            }
            catch { return null; }
        }

        internal static bool Same(object a, object b) => a is Il2CppObjectBase x && b is Il2CppObjectBase y && x.Pointer == y.Pointer;

        internal static GameObject GameObjectOf(object component)
        {
            try { return (component as Component)?.gameObject; } catch { return null; }
        }

        internal static Vector3 PosOf(object component)
        {
            try { var c = component as Component; return c != null ? c.transform.position : Vector3.zero; } catch { return Vector3.zero; }
        }

        // ---- liquid amounts (ItemLiquidVolume exists on both versions: it is only an integer of small units) ----
        internal static long Units(object volume) { try { return volume is ItemLiquidVolume v ? v.m_Units : 0L; } catch { return 0L; } }
        internal static object Volume(long units) => new ItemLiquidVolume { m_Units = units };
        private static long _unitsPerLiter;
        /// <summary>How many units one litre is (asked from the game once; 0 if it cannot say).</summary>
        internal static long UnitsPerLiter
        {
            get
            {
                if (_unitsPerLiter == 0)
                {
                    try { _unitsPerLiter = ItemLiquidVolume.FromLiters(1f).m_Units; } catch { _unitsPerLiter = 0; }
                    if (_unitsPerLiter <= 0) _unitsPerLiter = -1;
                }
                return _unitsPerLiter > 0 ? _unitsPerLiter : 0;
            }
        }
        internal static float Liters(long units) { long u = UnitsPerLiter; return u > 0 ? (float)units / u : 0f; }

        // ======================================================================== game types (names checked in refs 2.60)

        internal static Type SteamTrainT => T("Il2CppTLD.SteamTrain.SteamTrain");
        internal static Type TrainCarT => T("Il2CppTLD.SteamTrain.TrainCar");
        internal static Type DoorT => T("Il2CppTLD.SteamTrain.SteamTrainDoor");
        internal static Type EngineT => T("Il2CppTLD.SteamTrain.SteamTrainEngine");
        internal static Type BoilerT => T("Il2CppTLD.SteamTrain.SteamTrainBoiler");
        internal static Type ComponentT => T("Il2CppTLD.SteamTrain.SteamTrainComponent");
        internal static Type TankIntakeT => T("Il2CppTLD.SteamTrain.SteamTrainTankIntake");
        internal static Type FireboxT => T("Il2CppTLD.SteamTrain.SteamTrainFireboxInteraction");
        internal static Type SwitchT => T("Il2CppTLD.SteamTrain.SteamTrainTrackSwitch");
        internal static Type TurnTableT => T("Il2CppTLD.SteamTrain.SteamTrainTrackTurnTable");
        internal static Type ObstacleT => T("Il2CppTLD.SteamTrain.SteamTrainObstacle");
        internal static Type EventHelperT => T("Il2CppTLD.SteamTrain.SteamTrainEventHelper");
        internal static Type TrackSplineT => T("Il2CppTLD.SteamTrain.SteamTrainTrackSpline");
        internal static Type StopReasonT => T("Il2CppTLD.SteamTrain.TrainStopReason");
        internal static Type LiquidContainerT => T("Il2CppTLD.Gameplay.GenericLiquidContainer");
        internal static Type HeaterT => T("Il2Cpp.WhaleOilHeaterItem");
        internal static Type ExchangeBoxT => T("Il2CppTLD.IslandTransit.IslandTransitExchangeBox");
        internal static Type BoatT => T("Il2CppTLD.IslandTransit.IslandExchangeBoat");

        // ======================================================================== the train (TrainSync and others)

        /// <summary>The train car's id, the same in every game (its saved guid), or null.</summary>
        internal static string CarGuid(object car) => Get(car, "GUID") as string;

        /// <summary>The steam train whose cab the local player is in, or null (also null on 2.55 and in menus).</summary>
        internal static object TrainPlayerIsIn()
        {
            var t = SteamTrainT;
            if (t == null) return null;
            if (!Bool(GetStatic(t, "IsInsideSteamTrain"))) return null;
            return As(GetStatic(t, "ActiveSteamTrain"), t);
        }

        /// <summary>Is the local player in a train's cab right now? (cheap enough for a hook; false on 2.55)</summary>
        internal static bool InTrainCab()
        {
            var t = SteamTrainT;
            return t != null && Bool(GetStatic(t, "IsInsideSteamTrain"));
        }

        /// <summary>The train's engine (velocity, brakes, gear), or null.</summary>
        internal static object EngineOf(object train) => As(Get(train, "m_Engine"), EngineT);

        internal static float SpeedOf(object train)
        {
            var e = EngineOf(train);
            float v = e != null ? Float(Get(e, "Velocity")) : Float(Get(train, "Velocity"));
            return Mathf.Abs(v);
        }

        internal static bool BrakesOn(object train) => Bool(Get(EngineOf(train), "BrakesActive"));

        /// <summary>
        /// Take the local player out of the train's cab the way its door does (SteamTrain.ExitSteamTrain(door exit point)).
        /// For the rare case where a game put the player in a cab another player drives (a region copy that said "inside").
        /// </summary>
        internal static bool TryExitTrain(out string why)
        {
            why = null;
            var train = TrainPlayerIsIn();
            if (train == null) { why = "not in a train cab"; return false; }
            Transform exit = null;
            try
            {
                var go = GameObjectOf(train);
                var dt = DoorT;
                if (go != null && dt != null)
                    foreach (var c in go.GetComponentsInChildren(Il2CppType.From(dt), true))
                    {
                        var door = As(c, dt);
                        exit = Get(door, "m_ExitPoint") as Transform;
                        if (exit != null) break;
                    }
                // the door may sit outside the train's own objects: it names its train
                if (exit == null)
                    foreach (var door in FindAll(dt))
                        if (Same(Get(door, "m_ParentSteamTrain"), train) && (exit = Get(door, "m_ExitPoint") as Transform) != null) break;
            }
            catch (Exception e) { why = "door: " + e.Message; return false; }
            if (exit == null) { why = "no door exit point found"; return false; }
            if (!TryCall(train, "ExitSteamTrain", out _, exit)) { why = "ExitSteamTrain could not be called"; return false; }
            return true;
        }

        /// <summary>The guid of the train whose cupboard this container is (it moves with the train: match it by this, not by position), or null.</summary>
        internal static string TrainOfContainer(Container c)
        {
            if (c == null || SteamTrainT == null) return null;
            try
            {
                var train = InParent(c.gameObject, SteamTrainT);
                if (train == null) return null;
                return Same(Get(train, "m_Container"), c) ? CarGuid(train) : null;
            }
            catch { return null; }
        }

        /// <summary>
        /// Is this the Fulmar boat's stowage? It lives in the GLOBAL save (m_IslandExchangeBoatSerialized), which is copied
        /// to a joining friend once: its contents then exist in both games (see the wp17 report).
        /// </summary>
        internal static bool IsBoatStowage(Container c)
        {
            if (c == null || BoatT == null) return false;
            try
            {
                var boat = InParent(c.gameObject, BoatT);
                return boat != null && Same(Get(boat, "m_BoatContainer"), c);
            }
            catch { return false; }
        }

        private static readonly Dictionary<IntPtr, bool> _drivenFire = new();
        private static string _drivenScene;
        /// <summary>
        /// Is this Fire run by a 2.60 object (a whale-oil heater's invisible fire, the train boiler's fire)? Those follow
        /// their owner's on/off state, which wp17 shares; FireSync should not send or load them as ordinary fires.
        /// </summary>
        internal static bool IsDrivenFire(Fire f)
        {
            if (f == null || !Present) return false;
            try
            {
                // (0.15 review) the answers are kept by object address: once a region is left its fires are freed and a fire of
                // the next region may get the same address (an ordinary campfire taken for a heater's would never be shared)
                string scene = CoopMod.CurrentScene();
                if (scene != _drivenScene) { _drivenFire.Clear(); _drivenScene = scene; }
                var ptr = f.Pointer;
                if (_drivenFire.TryGetValue(ptr, out var known)) return known;
                bool driven = InParent(f.gameObject, HeaterT) != null || InParent(f.gameObject, BoilerT) != null || InParent(f.gameObject, SteamTrainT) != null;
                if (_drivenFire.Count > 500) _drivenFire.Clear();
                _drivenFire[ptr] = driven;
                return driven;
            }
            catch { return false; }
        }

        /// <summary>Is the player's control mode the train's (2.60 PlayerControlMode.InSteamTrain; compared by name)?</summary>
        internal static bool ControlModeIsTrain()
        {
            try { var pm = GameManager.GetPlayerManagerComponent(); return pm != null && pm.GetControlMode().ToString() == "InSteamTrain"; }
            catch { return false; }
        }
    }
}
