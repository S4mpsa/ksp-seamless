using System;
using System.Collections;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Seamless
{
    /// <summary>The only class touching Harmony, so the mod still loads (arrivals only) without it.</summary>
    internal static class HarmonyHook
    {
        private static void QuickLoadPrefix(string filename) { Transitions.NoteGameLoad(filename); }
        private static void KscLoadPrefix(string saveName) { Transitions.NoteGameLoad(saveName); }

        /// <summary>The game's scene loads are hooked, so a preloaded scene can be finished.</summary>
        internal static bool PreloadReady;

        internal static int TextureLoaderDeferrals;

        public static void Install()
        {
            var harmony = new Harmony("Seamless.Transitions");
            var target = AccessTools.Method(typeof(HighLogic), nameof(HighLogic.LoadScene), new[] { typeof(GameScenes) });
            harmony.Patch(target, prefix: new HarmonyMethod(typeof(HarmonyHook), nameof(LoadScenePrefix)));

            try
            {
                var buffered = AccessTools.Method(typeof(HighLogic), nameof(HighLogic.bufferedLoad), new[] { typeof(int), typeof(bool) });
                harmony.Patch(buffered, prefix: new HarmonyMethod(typeof(HarmonyHook), nameof(BufferedLoadPrefix)));
                // Where HighLogic.LoadScene loads the scene itself (KSP's unbuffered switches, every
                // switch on Retooled) bufferedLoad never runs: that call is ours as well.
                harmony.Patch(target, transpiler: new HarmonyMethod(typeof(HarmonyHook), nameof(LoadSceneTranspiler)));
                PreloadReady = true;
            }
            catch (Exception e) { Log.Warn("scene preload unavailable: " + e.Message); }

            // While a transition covers the screen, KSP's own ShowUI calls (its loading screen ending,
            // the flight scene starting) are held back: re-hiding the HUD a frame later let it flash.
            try
            {
                var ui = typeof(KSP.UI.UIMasterController);
                harmony.Patch(AccessTools.Method(ui, nameof(KSP.UI.UIMasterController.ShowUI)),
                              prefix: new HarmonyMethod(typeof(HarmonyHook), nameof(ShowUIPrefix)));
                var onShow = AccessTools.Method(ui, "OnShowUI");
                if (onShow != null)
                    harmony.Patch(onShow, prefix: new HarmonyMethod(typeof(HarmonyHook), nameof(ShowUIPrefix)));
            }
            catch (Exception e) { Log.Warn("HUD hold not installed: " + e.Message); }
            // Mods' own HUDs follow the onShowUI / onHideUI events: the show event is held back too.
            try
            {
                harmony.Patch(AccessTools.Method(typeof(EventVoid), nameof(EventVoid.Fire)),
                              prefix: new HarmonyMethod(typeof(HarmonyHook), nameof(EventFirePrefix)));
            }
            catch (Exception e) { Log.Warn("HUD event hold not installed: " + e.Message); }

            // Loading a save from inside a game: quickload (F9) and the flight pause menu's Load go
            // through QuickSaveLoad.quickLoad, the Space Center / Tracking Station / editor menus'
            // Load Game through KSCPauseMenu.onPipelineFinished. Noted, so the scene load that
            // follows reads as a save load (a "Fly" or a vessel switch also re-reads the save file).
            try
            {
                Type qsl = AccessTools.TypeByName("QuickSaveLoad"), ksm = AccessTools.TypeByName("KSCPauseMenu");
                var ql = qsl != null ? AccessTools.Method(qsl, "quickLoad") : null;
                if (ql != null) harmony.Patch(ql, prefix: new HarmonyMethod(typeof(HarmonyHook), nameof(QuickLoadPrefix)));
                var kl = ksm != null ? AccessTools.Method(ksm, "onPipelineFinished") : null;
                if (kl != null) harmony.Patch(kl, prefix: new HarmonyMethod(typeof(HarmonyHook), nameof(KscLoadPrefix)));
                if (ql == null || kl == null) Log.Warn("save-load hooks: " + (ql == null ? "QuickSaveLoad.quickLoad" : "") + (ql == null && kl == null ? ", " : "") + (kl == null ? "KSCPauseMenu.onPipelineFinished" : "") + " not found");
            }
            catch (Exception e) { Log.Warn("save-load hooks not installed: " + e.Message); }

            QuickStartCompat.Patch(harmony);

            // Mods' IMGUI windows need not follow those events (Kerbal Construction Time's don't): while
            // a transition holds the HUD, every OnGUI call gets its repaint and input events blanked.
            try
            {
                harmony.Patch(AccessTools.Method(typeof(GUIUtility), "BeginGUI"),
                              postfix: new HarmonyMethod(typeof(HarmonyHook), nameof(BeginGuiPostfix)));
            }
            catch (Exception e) { Log.Warn("IMGUI hold not installed: " + e.Message); }

            // muteAudio: the game's VolumeNormalizer eases the listener's volume back towards the master
            // volume every Update, all the way in one step on a long frame (a load). It is left out
            // while a transition holds the volume, or sound gets through until the next LateUpdate.
            try
            {
                harmony.Patch(AccessTools.Method(typeof(VolumeNormalizer), "Update"),
                              prefix: new HarmonyMethod(typeof(HarmonyHook), nameof(VolumeNormalizerPrefix)));
            }
            catch (Exception e) { Log.Warn("audio hold not installed: " + e.Message); }

            // KSPTextureLoader refuses blocking loads while a scene switch is pending (it would wait on
            // Unity's async queue). The queue is stalled the whole time a preloaded scene is held, so
            // it is told the switch is pending then too: its loads go async instead of hanging the game.
            try
            {
                Type tl = AccessTools.TypeByName("KSPTextureLoader.TextureLoader");
                var getter = tl != null ? AccessTools.PropertyGetter(tl, "PendingSceneSwitch") : null;
                if (getter != null)
                    harmony.Patch(getter, postfix: new HarmonyMethod(typeof(HarmonyHook), nameof(PendingSceneSwitchPostfix)));
            }
            catch (Exception e) { Log.Warn("KSPTextureLoader guard not installed: " + e.Message); }

            // EVE's cloud update has a Space Center branch that always places the 2D cloud layer as
            // the close-up (local) layer. The Space Center camera never leaves the ground, but our
            // planet shot switches the terrain off, EVE moves the layer to scaled space, and that
            // branch then put it in the wrong place: no clouds on the planet shot or in the zoom.
            // While Seamless has the terrain off there, EVE's update runs its flight branch (the
            // scene reads as flight for that one call), which places the scaled layer correctly.
            try
            {
                Type cp = AccessTools.TypeByName("Atmosphere.CloudsPQS");
                var upd = cp != null ? AccessTools.Method(cp, "Update") : null;
                if (upd != null)
                {
                    harmony.Patch(upd, prefix: new HarmonyMethod(typeof(HarmonyHook), nameof(CloudsUpdatePrefix)),
                                  finalizer: new HarmonyMethod(typeof(HarmonyHook), nameof(CloudsUpdateFinalizer)));
                    Log.Info("EVE clouds: scaled layer placement at the Space Center patched");
                }
            }
            catch (Exception e) { Log.Warn("EVE clouds patch not installed: " + e.Message); }

            // KSP's own terrain switch would put the home planet's terrain straight back on while a
            // Space Center far shot has it off (Transitions.HoldsTerrainOff)
            try
            {
                var pre = AccessTools.Method(typeof(PQSMod_CelestialBodyTransform), nameof(PQSMod_CelestialBodyTransform.OnPreUpdate));
                harmony.Patch(pre, prefix: new HarmonyMethod(typeof(HarmonyHook), nameof(BodyTransformPreUpdatePrefix)));
            }
            catch (Exception e) { Log.Warn("terrain hold not installed: " + e.Message); }

            // Switching to a craft that is not loaded: KSP saves and reloads the whole flight scene.
            // Where the craft is in space, Seamless loads it at the end of the camera flight and lets
            // KSP switch to it in place instead (Transitions.TakeOverSwitch).
            try
            {
                var sav = AccessTools.Method(typeof(FlightGlobals), "setActiveVessel", new[] { typeof(Vessel), typeof(bool), typeof(bool) });
                if (sav != null)
                {
                    harmony.Patch(sav, prefix: new HarmonyMethod(typeof(HarmonyHook), nameof(SetActiveVesselPrefix)));
                    InSceneSwitchReady = true;
                }
                else Log.Warn("in-place vessel switch unavailable: FlightGlobals.setActiveVessel not found");
            }
            catch (Exception e) { Log.Warn("in-place vessel switch not installed: " + e.Message); }

            // The Space Center camera's pivot (a SurfaceObject) remembers every transform under it,
            // the flight camera's children included, and puts each back in place when the scene is
            // left. A departure to another planet has the atmosphere and cloud mods drop the home
            // planet's effects on the way, some of them children of that camera: the game then threw
            // on the first destroyed one, and the rest of SpaceCenterCamera2's scene-switch handler
            // (handing the flight camera back, destroying itself) never ran.
            try
            {
                harmony.Patch(AccessTools.Method(typeof(SurfaceObject), nameof(SurfaceObject.ReturnToParent)),
                              prefix: new HarmonyMethod(typeof(HarmonyHook), nameof(ReturnToParentPrefix)));
            }
            catch (Exception e) { Log.Warn("Space Center pivot guard not installed: " + e.Message); }
        }

        /// <summary>Destroyed children are swapped for the pivot's own transform, which the game's
        /// loop skips.</summary>
        private static void ReturnToParentPrefix(Transform[] ___children, Transform ___trf)
        {
            try
            {
                if (___children == null || ___trf == null) return;
                int gone = 0;
                for (int i = 0; i < ___children.Length; i++)
                    if (___children[i] == null) { ___children[i] = ___trf; gone++; }
                if (gone > 0) Log.Info("Space Center camera pivot: " + gone + " of " + ___children.Length + " remembered transforms were destroyed, left out");
            }
            catch { }
        }

        internal static bool InSceneSwitchReady;

        private static bool SetActiveVesselPrefix(Vessel __0, bool __1, ref bool __result)
        {
            bool mine;
            try { mine = Transitions.TakeOverSwitch(__0, __1); }
            catch { mine = false; }
            if (!mine) return true;
            __result = true;
            return false;
        }

        private static bool BodyTransformPreUpdatePrefix(PQSMod_CelestialBodyTransform __instance)
        {
            try { return !Transitions.HoldsTerrainOff(__instance.sphere); }
            catch { return true; }
        }

        private static void CloudsUpdatePrefix(out GameScenes __state)
        {
            __state = HighLogic.LoadedScene;
            try { if (__state == GameScenes.SPACECENTER && Transitions.SpaceCenterTerrainOff) HighLogic.LoadedScene = GameScenes.FLIGHT; }
            catch { }
        }

        private static Exception CloudsUpdateFinalizer(Exception __exception, GameScenes __state)
        {
            HighLogic.LoadedScene = __state;
            return __exception;
        }

        private static bool LoadScenePrefix(GameScenes scene)
        {
            return Transitions.AllowLoadScene(scene);
        }

        private static bool BufferedLoadPrefix(int sceneToBeLoaded, ref IEnumerator __result)
        {
            IEnumerator mine;
            try { mine = ScenePreload.TakeOver(sceneToBeLoaded); }
            catch (Exception e) { Log.Warn("preloaded scene not used: " + e); mine = null; }
            if (mine == null) return true;
            __result = mine;
            return false;
        }

        private static IEnumerable<CodeInstruction> LoadSceneTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            return instructions.MethodReplacer(
                AccessTools.Method(typeof(SceneManager), nameof(SceneManager.LoadScene), new[] { typeof(int) }),
                AccessTools.Method(typeof(ScenePreload), nameof(ScenePreload.LoadScene)));
        }

        private static bool EventFirePrefix(EventVoid __instance)
        {
            if (!ReferenceEquals(__instance, GameEvents.onShowUI)) return true;
            try { return !Transitions.HoldingHud; }
            catch { return true; }
        }

        /// <summary>Runs before each MonoBehaviour's OnGUI. Controls draw on Repaint events and react
        /// to input events only; Layout stays, so GUILayout's bookkeeping is as on any frame.</summary>
        private static void BeginGuiPostfix()
        {
            try
            {
                if (!Transitions.HoldingHud) return;
                Event e = Event.current;
                if (e != null && e.type != EventType.Layout && e.type != EventType.Used) e.type = EventType.Ignore;
            }
            catch { }
        }

        private static bool VolumeNormalizerPrefix()
        {
            try { return !Transitions.HoldingAudio; }
            catch { return true; }
        }

        private static bool ShowUIPrefix()
        {
            try { return !Transitions.HoldingHud; }
            catch { return true; }
        }

        private static void PendingSceneSwitchPostfix(ref bool __result)
        {
            if (!__result && ScenePreload.Stalling)
            {
                __result = true;
                TextureLoaderDeferrals++;
            }
        }
    }
}
