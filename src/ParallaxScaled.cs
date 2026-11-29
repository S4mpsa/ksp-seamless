using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using UnityEngine;

namespace Seamless
{
    /// <summary>
    /// Parallax Continued draws the planets' far (scaled-space) models with its own textures, and
    /// keeps them loaded only in the scenes it expects the planets to be seen from - flight, the
    /// Tracking Station, the main menu. On leaving flight it unloads them all, and nothing loads them
    /// in the Space Center: a transition that flies there from the Space Center (to a craft at
    /// Minmus, the planet shot over Kerbin) showed the bodies untextured. Before such a move, the
    /// bodies it shows are loaded the way Parallax loads a body that comes into view; once the
    /// game is in flight or the Tracking Station, Parallax's own loading takes them over (and
    /// unloads what is too small to see). Fail-soft, inert without Parallax.
    /// </summary>
    internal static class ParallaxScaled
    {
        private static bool resolved;
        private static IDictionary bodies;       // ConfigLoader.parallaxScaledBodies (planet name -> ParallaxScaledBody)
        private static Type onDemandType;        // Parallax.Scaled_System.ScaledOnDemandComponent
        private static PropertyInfo loadedProp, loadingProp;
        private static MethodInfo loadMethod;

        private static bool Resolve()
        {
            if (resolved) return bodies != null && loadMethod != null;
            resolved = true;
            try
            {
                Type cfg = HarmonyLib.AccessTools.TypeByName("Parallax.ConfigLoader");
                Type body = HarmonyLib.AccessTools.TypeByName("Parallax.ParallaxScaledBody");
                onDemandType = HarmonyLib.AccessTools.TypeByName("Parallax.Scaled_System.ScaledOnDemandComponent");
                if (cfg == null || body == null) return false;
                FieldInfo f = cfg.GetField("parallaxScaledBodies", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                bodies = f != null ? f.GetValue(null) as IDictionary : null;
                loadedProp = body.GetProperty("Loaded");
                loadingProp = body.GetProperty("IsLoading");
                loadMethod = body.GetMethod("Load", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
                if (bodies != null && loadMethod != null) Log.Info("Parallax scaled-space textures found: loaded for transitions outside Parallax's scenes");
                return bodies != null && loadMethod != null;
            }
            catch (Exception e)
            {
                Log.Warn("Parallax scaled bodies not resolved: " + e.Message);
                bodies = null;
                return false;
            }
        }

        /// <summary>Loads the far-model textures of these bodies where Parallax is not managing them
        /// (no on-demand component on the body: the Space Center, the editors). Blocking, so only
        /// while no preloaded scene holds Unity's load queue.</summary>
        internal static void EnsureLoaded(IEnumerable<CelestialBody> list, string why)
        {
            if (list == null || ScenePreload.Stalling || !Resolve()) return;
            var done = new List<string>();
            var seen = new HashSet<CelestialBody>();
            Stopwatch sw = Stopwatch.StartNew();
            foreach (CelestialBody b in list)
            {
                if (b == null || !seen.Add(b)) continue;
                try
                {
                    if (b.scaledBody == null || !bodies.Contains(b.bodyName)) continue;
                    if (onDemandType != null && b.scaledBody.GetComponent(onDemandType) != null) continue;   // Parallax's own
                    object pb = bodies[b.bodyName];
                    if (pb == null) continue;
                    if (loadedProp != null && (bool)loadedProp.GetValue(pb, null)) continue;
                    if (loadingProp != null && (bool)loadingProp.GetValue(pb, null)) continue;
                    loadMethod.Invoke(pb, null);
                    done.Add(b.bodyName);
                }
                catch (Exception e)
                {
                    Exception inner = e is TargetInvocationException && e.InnerException != null ? e.InnerException : e;
                    Log.Warn("Parallax scaled textures for " + b.bodyName + " not loaded: " + inner.Message);
                }
            }
            if (done.Count > 0)
                Log.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "Parallax far-model textures loaded for {0} ({1}): {2:F0} ms", string.Join(", ", done.ToArray()), why, sw.Elapsed.TotalMilliseconds));
        }

        /// <summary>A body and the bodies it orbits, up to (not including) the star.</summary>
        internal static IEnumerable<CelestialBody> WithParents(CelestialBody b)
        {
            for (int i = 0; b != null && i < 8; i++)
            {
                if (b.isStar || b.referenceBody == null || b.referenceBody == b) { if (!b.isStar) yield return b; yield break; }
                yield return b;
                b = b.referenceBody;
            }
        }
    }
}
