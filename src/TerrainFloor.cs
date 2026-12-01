using System;
using UnityEngine;

namespace Seamless
{
    /// <summary>
    /// The terrain floor shared by every path (flights, zooms and the arrival shot): a soft max
    /// above the real ground, within 20 km of the surface (well above it nothing changes). The
    /// hand-back pose is never clamped - the floor lets go as the move lands, so the resume pose
    /// is exact.
    /// </summary>
    internal static class TerrainFloor
    {
        /// <summary>Ground found at a point: the real terrain (+ buildings within 30 km), never below
        /// the sea. Raycast-based; only within range.</summary>
        public static double GroundRadius(CelestialBody b, Vector3d p, bool withBuildings)
        {
            Vector3d rel = p - b.position;
            double r = rel.magnitude;
            double g = -1.0;
            if (r < 1.0) return b.Radius;
            Vector3d up = rel / r;
            double terrain = -1.0;
            try
            {
                // by latitude / longitude: PQS.GetRelativePosition uses the PQS's cached rotation,
                // which read the terrain somewhere else (1030 m under the VAB at the Space Center)
                if (b.pqsController != null)
                    terrain = b.Radius + b.TerrainAltitude(b.GetLatitude(p), b.GetLongitude(p), true);
            }
            catch { }
            if (double.IsNaN(terrain)) terrain = -1.0;
            if (withBuildings && r - b.Radius < 30000.0)
            {
                try
                {
                    if (Physics.Raycast((Vector3)(p + up * 3000.0), (Vector3)(-up), out RaycastHit hit, 6000f, 1 << 15, QueryTriggerInteraction.Ignore))
                        g = ((Vector3d)hit.point - b.position).magnitude;
                }
                catch { }
                // ground slabs and aprons count; a roof, canopy or crane over the spot does not
                if (g > 0.0 && terrain > 0.0 && g > terrain + 25.0) g = terrain;
            }
            if (g < 0.0) g = terrain;
            if (g < 0.0) g = b.Radius;
            if (b.ocean) g = Math.Max(g, b.Radius);
            return g;
        }

        /// <summary>Keeps a camera above the terrain + margin with a soft floor: well above it nothing
        /// changes, near it the camera eases up smoothly (a hard clamp shows as a sudden flat
        /// glide along the ground).</summary>
        public static Vector3d SoftGround(CelestialBody b, Vector3d cam, double margin, double k)
        {
            if (b == null) return cam;
            Vector3d rel = cam - b.position;
            double r = rel.magnitude;
            if (r < 1.0 || r - b.Radius > 20000.0) return cam;
            double floor = GroundRadius(b, cam, false) + margin;
            double h = r - floor;
            double hs = 0.5 * (h + Math.Sqrt(h * h + k * k));   // smooth max(h, 0)
            if (hs - h < 0.01) return cam;
            return b.position + rel * ((floor + hs) / r);
        }
    }
}
