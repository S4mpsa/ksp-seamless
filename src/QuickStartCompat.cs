using System;
using System.Reflection;
using HarmonyLib;

namespace Seamless
{
    /// <summary>
    /// QuickStart (linuxgurugamer's QuickMods) skips the main menu: it loads the last save into the
    /// Space Center and, set to a craft, the Tracking Station or the VAB / SPH, loads that scene
    /// from the Space Center as soon as it is ready. Read by reflection, inert without it.
    /// </summary>
    internal static class QuickStartCompat
    {
        private static bool resolved;
        private static FieldInfo ended;          // QLoading.Ended: QuickStart is done (or aborted with Escape)
        private static PropertyInfo instance;    // QSettings.Instance
        private static FieldInfo enabled, gameScene;

        private static bool Resolve()
        {
            if (resolved) return ended != null && instance != null && enabled != null && gameScene != null;
            resolved = true;
            try
            {
                Type loading = AccessTools.TypeByName("QuickStart.QLoading");
                Type settings = AccessTools.TypeByName("QuickStart.QSettings");
                if (loading == null || settings == null) return false;
                ended = AccessTools.Field(loading, "Ended");
                instance = AccessTools.Property(settings, "Instance");
                enabled = AccessTools.Field(settings, "Enabled");
                gameScene = AccessTools.Field(settings, "gameScene");
                bool ok = ended != null && instance != null && enabled != null && gameScene != null;
                if (ok) Log.Info("QuickStart found: its loads are joined into one transition");
                return ok;
            }
            catch (Exception e)
            {
                Log.Warn("QuickStart not read: " + e.Message);
                ended = null;
                return false;
            }
        }

        /// <summary>QuickStart is still skipping ahead and will load <paramref name="target"/>
        /// (a craft, the Tracking Station or the VAB / SPH) from the Space Center.</summary>
        internal static bool Continuing(out GameScenes target)
        {
            target = GameScenes.SPACECENTER;
            if (!Resolve()) return false;
            try
            {
                if ((bool)ended.GetValue(null)) return false;
                object s = instance.GetValue(null, null);
                if (s == null || !(bool)enabled.GetValue(s)) return false;
                target = (GameScenes)(int)gameScene.GetValue(s);
                return target == GameScenes.FLIGHT || target == GameScenes.TRACKSTATION || target == GameScenes.EDITOR;
            }
            catch { return false; }
        }

        /// <summary>Its full-screen "skipping" notice (black by default) is drawn in OnGUI over
        /// everything; while a transition runs, the card says the same.</summary>
        internal static void Patch(Harmony harmony)
        {
            try
            {
                Type persistent = AccessTools.TypeByName("QuickStart.QuickStart_Persistent");
                MethodInfo skipping = persistent != null ? AccessTools.Method(persistent, "SkippingScreen") : null;
                if (skipping != null)
                    harmony.Patch(skipping, prefix: new HarmonyMethod(typeof(QuickStartCompat), nameof(NotDuringTransition)));
                // set to a craft, it opens the pause menu ~2 s after the flight is ready: after the arrival
                Type flight = AccessTools.TypeByName("QuickStart.QFlight");
                MethodInfo fixedUpdate = flight != null ? AccessTools.Method(flight, "FixedUpdate") : null;
                if (fixedUpdate != null)
                    harmony.Patch(fixedUpdate, prefix: new HarmonyMethod(typeof(QuickStartCompat), nameof(NotDuringTransition)));
            }
            catch (Exception e) { Log.Warn("QuickStart patches not installed: " + e.Message); }
        }

        private static bool NotDuringTransition()
        {
            try { return !Transitions.Busy; }
            catch { return true; }
        }
    }
}
