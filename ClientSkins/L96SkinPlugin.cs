// L96 Skins client plugin 1.6.0
//
// Two jobs:
//  1. Make BepInEx load L96Skins.dll so the game can resolve the script class L96Skins.L96SkinItem that the skin bundles reference
//     (assembly name MUST stay "L96Skins").
//  2. Stop the skin chip prefabs (skin_l96_*) from throwing inside EFT's prefab pool.
//
// Why 2 is needed: the skin items are Mod items, so EFT builds them through WeaponPrefab, but the chip prefab has no valid
// WeaponPrefab._weaponObject. The game logs "Invalid _weaponObject: skin_l96_tiger" / "_objectInstance == null" and then
// WeaponPrefab.ReturnToPool throws a NullReferenceException (seen in errors.log, called from ItemIconCreator.RenderModel).
// That exception escapes the icon renderer, so the icon for the skin (and whatever is queued behind it) is never finished.
//
// The guards below are Harmony FINALIZERS: they only swallow a NullReferenceException, and only when the object is one of our
// skin prefabs (GameObject name starts with "skin_l96_"). Every other exception, and every other prefab, is left alone, so
// other mods that patch the same methods (7Bpencil WeaponCamoAndStickers / MaterialEditor) are not affected.
//
// Types are resolved by name at runtime, so this file does not need Assembly-CSharp.dll to compile.
using System;
using System.Reflection;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace L96Skins
{
    [BepInPlugin("com.l96.skins", "L96 Skins", "1.6.0")]
    public class L96SkinPlugin : BaseUnityPlugin
    {
        internal static ManualLogSource Log;
        const string SkinPrefix = "skin_l96_";
        static int swallowed;

        void Awake()
        {
            Log = Logger;
            L96SkinItem.LogHook = msg => Log.LogInfo(msg);
            Logger.LogInfo("L96 skins runtime loaded (L96Skins.L96SkinItem is available to skin bundles)");

            var harmony = new Harmony("com.l96.skins");
            var guard = new HarmonyMethod(typeof(L96SkinPlugin).GetMethod("PoolFinalizer", BindingFlags.Static | BindingFlags.NonPublic));
            var returnGuard = new HarmonyMethod(typeof(L96SkinPlugin).GetMethod("ReturnFinalizer", BindingFlags.Static | BindingFlags.NonPublic));

            // WeaponPrefab is in the global namespace in Assembly-CSharp (see the stack trace in errors.log)
            var weaponPrefab = AccessTools.TypeByName("WeaponPrefab");
            if (weaponPrefab == null)
            {
                Logger.LogWarning("WeaponPrefab type not found, pool guards not installed");
                return;
            }

            foreach (var name in new[] { "ReturnToPool", "OnCreatePoolRoleModel" })
            {
                try
                {
                    // declared first (avoids HarmonyX's "patch the declared method" warning), inherited as a fallback
                    var m = AccessTools.DeclaredMethod(weaponPrefab, name) ?? AccessTools.Method(weaponPrefab, name);
                    if (m == null) { Logger.LogWarning("WeaponPrefab." + name + " not found, guard skipped"); continue; }
                    harmony.Patch(m, finalizer: name == "ReturnToPool" ? returnGuard : guard);
                    Logger.LogInfo("pool guard installed on WeaponPrefab." + name);
                }
                catch (Exception e)
                {
                    Logger.LogWarning("could not guard WeaponPrefab." + name + ": " + e.Message);
                }
            }
        }

        static bool IsSkin(object instance)
        {
            try
            {
                var c = instance as Component;
                if (c == null) return false;
                var go = c.gameObject;
                return go != null && go.name != null && go.name.StartsWith(SkinPrefix, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        // WeaponPrefab.ReturnToPool for a skin item. The game's own method throws for the skin chip prefab BEFORE it deactivates the object,
        // so a removed / replaced skin stayed active and attached to the weapon's mod_skin slot (new skin could not take over, NONE did not
        // restore the default). Do the "return" ourselves: switch the item off (L96SkinItem.OnDisable puts the weapon's materials back).
        static Exception ReturnFinalizer(Exception __exception, object __instance)
        {
            if (!IsSkin(__instance)) return __exception;
            try { ((Component)__instance).gameObject.SetActive(false); } catch { }
            if (__exception == null) return null;
            if (__exception is NullReferenceException)
            {
                if (++swallowed <= 5)
                {
                    string n = "?";
                    try { n = ((Component)__instance).gameObject.name; } catch { }
                    Log.LogWarning("[pool guard] swallowed NullReferenceException in ReturnToPool for '" + n + "' (item deactivated)");
                }
                return null;
            }
            return __exception;
        }

        // Harmony finalizer: returning null swallows the exception, returning it unchanged re-throws it.
        static Exception PoolFinalizer(Exception __exception, object __instance)
        {
            if (__exception == null) return null;
            if (__exception is NullReferenceException && IsSkin(__instance))
            {
                // log the first few only, the icon renderer can hit this a lot
                if (++swallowed <= 5)
                {
                    string n = "?";
                    try { n = ((Component)__instance).gameObject.name; } catch { }
                    Log.LogWarning("[pool guard] swallowed NullReferenceException for '" + n + "'");
                }
                return null;
            }
            return __exception;
        }
    }
}
