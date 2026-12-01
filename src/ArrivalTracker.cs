using System;
using System.Collections.Generic;

namespace Seamless
{
    /// <summary>
    /// Per-vessel memory: the bodies this vessel has already "arrived" at (saved with the vessel).
    /// A vessel seen for the first time is seeded with the body it is at when it is not still
    /// arriving there (sitting on the ground, or already on a closed orbit), so existing saves and
    /// fresh launches do not get a shot of the body they started from.
    /// </summary>
    public class ArrivalTracker : VesselModule
    {
        private readonly HashSet<string> visited = new HashSet<string>();
        private bool seeded;

        public bool HasVisited(CelestialBody b) { return b != null && visited.Contains(b.bodyName); }

        public void MarkVisited(CelestialBody b)
        {
            if (b != null) visited.Add(b.bodyName);
            seeded = true;
        }

        /// <summary>Called by the director before it looks at a vessel.</summary>
        public void EnsureSeeded()
        {
            if (seeded || vessel == null || vessel.mainBody == null) return;
            seeded = true;
            if (vessel.LandedOrSplashed || vessel.situation == Vessel.Situations.PRELAUNCH || Arrival.IsCaptured(vessel.orbit, vessel.mainBody))
                visited.Add(vessel.mainBody.bodyName);
        }

        // KSP loads every craft's vessel modules inside FlightState.Load, before it sets the game
        // clock from the save, and does not catch what they throw: an exception here (in 1.2.3.0, a
        // string.Split overload KSP 1.12's runtime does not have) left the game at date zero. The
        // reading is in its own method so even a method that cannot be compiled is caught here.
        protected override void OnLoad(ConfigNode node)
        {
            visited.Clear();
            seeded = false;
            try { Read(node); }
            catch (Exception e) { Log.Warn("arrival tracker not read for " + (vessel != null ? vessel.vesselName : "a vessel") + ": " + e.Message); }
        }

        private void Read(ConfigNode node)
        {
            string v = node.GetValue("visited");
            if (!string.IsNullOrEmpty(v))
                foreach (string s in v.Split(Semicolon))
                    if (s.Length > 0) visited.Add(s);
            string sd = node.GetValue("seeded");
            seeded = sd != null && bool.TryParse(sd, out bool r) && r;
        }

        // Split(char[]): a single-char Split(';') binds to Split(char, StringSplitOptions) when
        // compiled against a newer runtime (Retooled's), which KSP 1.12 does not have
        private static readonly char[] Semicolon = { ';' };

        protected override void OnSave(ConfigNode node)
        {
            try
            {
                node.SetValue("visited", string.Join(";", visited), true);
                node.SetValue("seeded", seeded.ToString(), true);
            }
            catch (Exception e) { Log.Warn("arrival tracker not saved: " + e.Message); }
        }


    }
}
