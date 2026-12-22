using System.Collections.Generic;
using Game.Simulation;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    public sealed partial class LandfillPreparationSystem
    {
        // Survey the proposed join, including between the two shoulder ends.
        // One-metre samples and a 6.25 m target leave room for shoreline sampling error.
        internal sealed class CornerShoreline
        {
            internal int Index, Attempt;
            internal const float Target = 6.25f;
            private readonly Dictionary<int2, List<float2>> wet = new Dictionary<int2, List<float2>>();
            private readonly HashSet<int2> sampled = new HashSet<int2>();

            internal float Clearance(WaterSystem system, List<float2> ring)
            {
                var water = system.GetSurfaceData(out var ready);
                ready.Complete();
                if (!water.isCreated || !water.hasDepths) return -1;
                float2 lo = ring[0], hi = ring[0];
                foreach (var p in ring) { lo = math.min(lo,p); hi = math.max(hi,p); }
                int2 first = (int2)math.floor((lo - 12f) / 8f);
                int2 last = (int2)math.floor((hi + 12f) / 8f);
                float nearest = 144f;
                for (int z = first.y; z <= last.y; z++)
                for (int x = first.x; x <= last.x; x++)
                {
                    int2 key = new int2(x,z);
                    float2 low = (float2)key * 8f;
                    if (sampled.Add(key))
                    {
                        for (int v = 0; v < 8; v++)
                        for (int u = 0; u < 8; u++)
                        {
                            float2 point = low + new float2(u + .5f,v + .5f);
                            if (WaterUtils.SampleDepth(ref water,new float3(point.x,0,point.y)) < .05f) continue;
                            if (!wet.TryGetValue(key,out var list)) wet[key] = list = new List<float2>();
                            list.Add(point);
                        }
                    }
                    if (!wet.TryGetValue(key,out var points)) continue;
                    foreach (float2 point in points)
                    {
                        if (math.distancesq(point,math.clamp(point,lo,hi)) >= nearest) continue;
                        if (LandfillOutwardCornerGrade.InsideRing(ring,point)) return 0f;
                        for (int k = 0; k < ring.Count; k++)
                        {
                            float2 a = ring[k], dir = ring[(k+1)%ring.Count] - a;
                            float t = math.saturate(math.dot(point-a,dir)/math.max(.000001f,math.lengthsq(dir)));
                            nearest = math.min(nearest,math.distancesq(point,a+dir*t));
                            if (nearest < Target * Target) return math.sqrt(nearest);
                        }
                    }
                }
                return math.sqrt(nearest);
            }
        }
    }
}
