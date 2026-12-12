using System;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Il2Cpp;

namespace TLDCoop
{
    /// <summary>
    /// Game methods whose signature differs between the game versions the mod runs on (2.55, 2.60, 2.61). The mod is
    /// compiled against 2.60; a direct call to a method a version changed would make the whole calling method fail to
    /// compile at run time on that version, so these are found by reflection once and called through here.
    /// </summary>
    internal static class GameCompat
    {
        private static MethodInfo _deserialize;
        private static int _deserializeKind; // 0 = not looked yet, 1 = last parameter is a bool (2.55, 2.60), 2 = a callback (2.61), -1 = none

        /// <summary>
        /// GearItem.InstantiateAndDeserializeGearItem(prefab name, serialized item, no parent, no positioning fix).
        /// 2.61 replaced its last parameter, bool instantiatedInContainer (always false here), with
        /// Action&lt;GearItem&gt; preDeserializeCallback (none here).
        /// </summary>
        internal static GearItem InstantiateAndDeserializeGearItem(string prefabName, string serialized)
        {
            if (_deserializeKind == 0)
            {
                _deserializeKind = -1;
                foreach (var m in typeof(GearItem).GetMethods(BindingFlags.Public | BindingFlags.Static))
                {
                    if (m.Name != "InstantiateAndDeserializeGearItem") continue;
                    var p = m.GetParameters();
                    if (p.Length != 5 || p[0].ParameterType != typeof(string) || p[1].ParameterType != typeof(string)) continue;
                    _deserialize = m;
                    _deserializeKind = p[4].ParameterType == typeof(bool) ? 1 : 2;
                    break;
                }
                if (_deserializeKind < 0) CoopMod.Log("Items: GearItem.InstantiateAndDeserializeGearItem(name, data, ...) is not in this game version: friends' items cannot be made here");
            }
            if (_deserializeKind < 0) throw new MissingMethodException("GearItem", "InstantiateAndDeserializeGearItem");
            object last = _deserializeKind == 1 ? (object)false : null;
            try { return (GearItem)_deserialize.Invoke(null, new object[] { prefabName, serialized, null, false, last }); }
            catch (TargetInvocationException e) when (e.InnerException != null) { ExceptionDispatchInfo.Capture(e.InnerException).Throw(); throw; }
        }
    }
}
