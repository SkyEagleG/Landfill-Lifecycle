using System.Collections.Generic;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    internal static class LandfillGradingFootprints
    {
        // Match the planner's 4 m setback, allowing 2 mm for saved coordinates and native precision.
        private const float MoundSetback = 3.998f;

        internal static bool MoundFits(IReadOnlyList<float2> outline, float2 center, float radius)
        {
            if (outline.Count < 3 || !math.all(math.isfinite(center)) || !math.isfinite(radius) || radius <= 0f)
                return false;

            float clearance = radius + MoundSetback;
            float clearanceSquared = clearance * clearance;
            bool inside = false;
            for (int index = 0; index < outline.Count; index++)
            {
                float2 a = outline[index], b = outline[(index + 1) % outline.Count];
                if (!math.all(math.isfinite(a)) || !math.all(math.isfinite(b))) return false;

                float2 edge = b - a;
                float lengthSquared = math.lengthsq(edge);
                float along = lengthSquared > 0f ? math.saturate(math.dot(center - a, edge) / lengthSquared) : 0f;
                if (math.distancesq(center, a + along * edge) < clearanceSquared) return false;

                // Count a vertex once by comparing the endpoints on opposite sides of the ray.
                if ((a.y > center.y) != (b.y > center.y) &&
                    center.x < a.x + (center.y - a.y) * edge.x / edge.y)
                    inside = !inside;
            }
            return inside;
        }
    }
}
