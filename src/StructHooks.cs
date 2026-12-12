using System;
using HarmonyLib;
using Il2Cpp;

namespace TLDCoop
{
    /// <summary>
    /// wp4's Harmony hooks on the game's own moments (built, dismantled, forced, cleared, the start of an action two
    /// players could do at once, the snare roll). Applied by hand, each on its own: a member one game version lacks
    /// only leaves that hook out (the watchers in StructureSync still see the change a moment later). Every hook first
    /// checks, cheaply, that a shared world is being played; single player runs the game's code untouched.
    /// </summary>
    internal static class StructHooks
    {
        internal static int Ok, Tried;
        private static readonly System.Collections.Generic.HashSet<string> _said = new();

        internal static void Apply(HarmonyLib.Harmony h)
        {
            Ok = 0; Tried = 0;
            // snow shelters
            Patch(h, typeof(SnowShelter), nameof(SnowShelter.BuildFinished), Type.EmptyTypes, null, nameof(ShelterBuilt));
            Patch(h, typeof(SnowShelter), nameof(SnowShelter.DismantleFinished), Type.EmptyTypes, nameof(ShelterDismantlePre), nameof(ShelterDismantlePost));
            Patch(h, typeof(SnowShelter), nameof(SnowShelter.RepairFinished), new[] { typeof(int), typeof(int) }, null, nameof(ShelterRepaired));
            Patch(h, typeof(Panel_SnowShelterInteract), nameof(Panel_SnowShelterInteract.OnDismantle), Type.EmptyTypes, nameof(ShelterMayDismantle), null);
            // ropes
            Patch(h, typeof(RopeAnchorPoint), nameof(RopeAnchorPoint.ActionFinished), Type.EmptyTypes, null, nameof(RopeActionFinished));
            Patch(h, typeof(RopeAnchorPoint), nameof(RopeAnchorPoint.PerformInteraction), Type.EmptyTypes, nameof(RopeMayUse), null);
            // ice fishing holes
            Patch(h, typeof(Panel_IceFishingHoleClear), nameof(Panel_IceFishingHoleClear.OnBreakIceComplete), new[] { typeof(bool), typeof(bool), typeof(float) }, nameof(IceBreakPre), nameof(IceBreakPost));
            Patch(h, typeof(IceFishingHole), nameof(IceFishingHole.PerformInteraction), Type.EmptyTypes, nameof(IceMayUse), null);
            Patch(h, typeof(Panel_IceFishing), nameof(Panel_IceFishing.Launch), new[] { typeof(IceFishingHole) }, null, nameof(IceLaunched));
            // locks
            Patch(h, typeof(Lock), nameof(Lock.FinishForceLock), new[] { typeof(bool) }, null, nameof(LockForced));
            Patch(h, typeof(LockedInteraction), nameof(LockedInteraction.FinishForceLock), new[] { typeof(bool) }, null, nameof(LockInteractionForced));
            Patch(h, typeof(Lock), nameof(Lock.SetLockState), new[] { typeof(LockState) }, nameof(LockSetPre), nameof(LockSetPost));
            // snares: one game rolls
            Patch(h, typeof(SnareItem), nameof(SnareItem.CheckForCatch), Type.EmptyTypes, nameof(SnareMayRoll), null);
            Patch(h, typeof(SnareItem), nameof(SnareItem.DoRoll), Type.EmptyTypes, nameof(SnareMayRoll), null);
            Patch(h, typeof(SnareItem), nameof(SnareItem.SkipCheckDueToPlayerProximity), Type.EmptyTypes, null, nameof(SnareFriendNear));
            // rock caches (scene object + the world's list)
            Patch(h, typeof(RockCache), nameof(RockCache.BuildFinished), Type.EmptyTypes, null, nameof(CacheBuilt));
            Patch(h, typeof(RockCache), nameof(RockCache.DismantleFinished), Type.EmptyTypes, nameof(CacheDismantlePre), nameof(CacheDismantlePost));
            Patch(h, typeof(RockCache), nameof(RockCache.OnDismantle), Type.EmptyTypes, nameof(CacheMayDismantle), null);
            Patch(h, typeof(RockCacheManager), nameof(RockCacheManager.AddRockCacheInfo), new[] { typeof(RockCache) }, null, nameof(CacheInfo));
            Patch(h, typeof(RockCacheManager), nameof(RockCacheManager.RemoveRockCacheInfo), new[] { typeof(RockCache) }, null, nameof(CacheInfo));
            Patch(h, typeof(RockCacheManager), nameof(RockCacheManager.UpdateRockCacheName), new[] { typeof(RockCache), typeof(string) }, null, nameof(CacheInfo));
            Patch(h, typeof(RockCacheManager), nameof(RockCacheManager.UpdateRockCacheUserText), new[] { typeof(RockCache), typeof(string) }, null, nameof(CacheInfo));
            Patch(h, typeof(RockCacheManager), nameof(RockCacheManager.UpdateRockCacheName), new[] { typeof(string), typeof(string) }, null, nameof(CacheInfoGuid));
            Patch(h, typeof(RockCacheManager), nameof(RockCacheManager.UpdateRockCacheUserText), new[] { typeof(string), typeof(string) }, null, nameof(CacheInfoGuid));
            // travois: one player takes it at a time
            Patch(h, typeof(Il2CppTLD.BigCarry.TravoisBigCarryItem), nameof(Il2CppTLD.BigCarry.TravoisBigCarryItem.CarryCallback), Type.EmptyTypes, nameof(TravoisMayTake), null);
            Patch(h, typeof(Il2CppTLD.BigCarry.TravoisBigCarryItem), nameof(Il2CppTLD.BigCarry.TravoisBigCarryItem.PickupCallback), Type.EmptyTypes, nameof(TravoisMayTake), null);
            CoopMod.Log($"Structures: {Ok} of {Tried} hooks in place");
        }

        private static void Patch(HarmonyLib.Harmony h, Type type, string method, Type[] args, string prefix, string postfix)
        {
            Tried++;
            try
            {
                var m = AccessTools.Method(type, method, args);
                if (m == null) { CoopMod.Log($"Structures: {type.Name}.{method} is not in this game version: that hook is left out"); return; }
                HookGuard.Patch(h, m,
                    prefix: prefix == null ? null : new HarmonyMethod(typeof(StructHooks), prefix),
                    postfix: postfix == null ? null : new HarmonyMethod(typeof(StructHooks), postfix));
                Ok++;
            }
            catch (Exception e) { CoopMod.Log($"Structures: could not hook {type.Name}.{method}: {e.Message}"); }
        }

        private static void Oops(string what, Exception e) { if (_said.Add(what)) CoopMod.Log($"Structures: {what} hook: {e.Message} (said once)"); }
        private static bool Skip => StructureSync.Off || StructureSync.Applying;
        private static StructureSync S => StructureSync.Instance;

        // ---- snow shelters ----
        private static void ShelterBuilt(SnowShelter __instance) { if (Skip) return; try { S.Shelters.OnBuilt(__instance); } catch (Exception e) { Oops("shelter built", e); } }
        private static void ShelterRepaired(SnowShelter __instance) { if (Skip) return; try { S.Shelters.OnRepaired(__instance); } catch (Exception e) { Oops("shelter repaired", e); } }
        private static void ShelterDismantlePre(SnowShelter __instance) { if (Skip) return; try { S.Shelters.BeforeDismantle(__instance); } catch (Exception e) { Oops("shelter dismantle", e); } }
        private static void ShelterDismantlePost(SnowShelter __instance) { if (Skip) return; try { S.Shelters.AfterDismantle(__instance); } catch (Exception e) { Oops("shelter dismantled", e); } }

        // Skipping the game's code here is on purpose: taking a shelter down while a friend sits in it (or while a friend
        // takes it down too) would pull it away over their head or give its sticks and cloth twice.
        private static bool ShelterMayDismantle(Panel_SnowShelterInteract __instance)
        {
            if (Skip) return true;
            try { return S.Shelters.MayDismantle(__instance); } catch (Exception e) { Oops("shelter may dismantle", e); return true; }
        }

        // ---- ropes ----
        private static void RopeActionFinished(RopeAnchorPoint __instance) { if (Skip) return; try { S.Ropes.OnActionFinished(__instance); } catch (Exception e) { Oops("rope action", e); } }

        // Skipped on purpose when a friend is on the rope (taking it would drop them) or uses the anchor (two takes = two ropes).
        private static bool RopeMayUse(RopeAnchorPoint __instance)
        {
            if (Skip) return true;
            try { return S.Ropes.MayUse(__instance); } catch (Exception e) { Oops("rope may use", e); return true; }
        }

        // ---- ice fishing holes ----
        private static void IceBreakPre(Panel_IceFishingHoleClear __instance) { if (Skip) return; try { S.Ice.BeforeBreak(__instance); } catch (Exception e) { Oops("ice break", e); } }
        private static void IceBreakPost(bool success) { if (Skip) return; try { S.Ice.AfterBreak(success); } catch (Exception e) { Oops("ice broken", e); } }

        // Skipped on purpose when a friend is fishing at this (cleared) hole: one hole, one player.
        private static bool IceMayUse(IceFishingHole __instance)
        {
            if (Skip) return true;
            try { return S.Ice.MayUse(__instance); } catch (Exception e) { Oops("ice may use", e); return true; }
        }
        private static void IceLaunched(IceFishingHole ifh) { if (Skip) return; try { S.Ice.OnLaunched(ifh); } catch (Exception e) { Oops("ice launched", e); } }

        // ---- locks ----
        private static void LockForced(Lock __instance, bool complete) { if (Skip) return; try { S.Locks.OnForced(__instance, complete); } catch (Exception e) { Oops("lock forced", e); } }
        private static void LockInteractionForced(LockedInteraction __instance, bool complete)
        {
            if (Skip) return;
            try { var l = __instance != null ? __instance.Lock : null; if (l != null) S.Locks.OnForced(l, complete); } catch (Exception e) { Oops("locked interaction", e); }
        }
        private static void LockSetPre(Lock __instance) { if (Skip) return; try { S.Locks.BeforeSet(__instance); } catch (Exception e) { Oops("lock set", e); } }
        private static void LockSetPost(Lock __instance) { if (Skip) return; try { S.Locks.AfterSet(__instance); } catch (Exception e) { Oops("lock set (after)", e); } }

        // ---- snares ----
        // Skipping the game's roll is on purpose: in a region two players share, one game rolls (the lowest id; the host
        // when there) and sends its result; the others would otherwise roll their own rabbit for the same snare.
        private static bool SnareMayRoll()
        {
            if (StructureSync.Off || SnareKindRolls()) return true;
            StructureSync.SnareKind.RollsSkipped++;
            return false;
        }
        private static bool SnareKindRolls() => StructureSync.SnareKind.RollHere;

        // The game does not roll while its player is near the snare; a friend standing there counts the same.
        private static void SnareFriendNear(SnareItem __instance, ref bool __result)
        {
            if (__result || StructureSync.Off) return;
            try { if (S.FriendNear(__instance.transform.position, 25f, 30f) != null) __result = true; } catch (Exception e) { Oops("snare proximity", e); }
        }

        // ---- rock caches ----
        private static void CacheBuilt(RockCache __instance) { if (Skip) return; try { S.Caches.OnBuilt(__instance); } catch (Exception e) { Oops("cache built", e); } }
        private static void CacheDismantlePre(RockCache __instance) { if (Skip) return; try { S.Caches.BeforeDismantle(__instance); } catch (Exception e) { Oops("cache dismantle", e); } }
        private static void CacheDismantlePost(RockCache __instance) { if (Skip) return; try { S.Caches.AfterDismantle(__instance); } catch (Exception e) { Oops("cache dismantled", e); } }

        // Skipped on purpose while a friend dismantles the same cache (both would get its rocks and sticks back).
        private static bool CacheMayDismantle(RockCache __instance)
        {
            if (Skip) return true;
            try { return S.Caches.MayDismantle(__instance); } catch (Exception e) { Oops("cache may dismantle", e); return true; }
        }
        private static void CacheInfo(RockCache rc) { if (Skip || rc == null) return; try { S.Caches.OnListChanged(StructureSync.CacheKind.KeyOfCache(rc, false)); } catch (Exception e) { Oops("cache list", e); } }
        // ---- travois ----
        // Skipped on purpose while a friend takes the same travois (two would pull or pack one: it and its load doubled).
        private static bool TravoisMayTake(Il2CppTLD.BigCarry.TravoisBigCarryItem __instance)
        {
            if (Skip) return true;
            try { return S.Travois.MayTake(__instance); } catch (Exception e) { Oops("travois may take", e); return true; }
        }

        private static void CacheInfoGuid(string rockCacheGuid) { if (Skip) return; try { S.Caches.OnListChanged(rockCacheGuid); } catch (Exception e) { Oops("cache list (guid)", e); } }
    }
}
