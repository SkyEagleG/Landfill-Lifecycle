using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Game.Simulation;
using Unity.Entities;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    public sealed partial class LandfillPreparationSystem
    {
        internal const float MaxGradeRun = 48f;
        private const float GradeScanSlice = 24f;
        private const int GradeSampleLimit = 120000;
        private const int GradeCornerSampleLimit = 20000;

        private sealed class GradeTerrainScan
        {
            public readonly float2[] Outline;
            public readonly float Winding;
            public readonly List<float4>[] Samples;
            public readonly float Run;
            public float2 GridOrigin, GridStep;
            public float[] CornerHeights;
            public readonly List<float3> CornerGround = new List<float3>();
            public int Edge, Count, Corner, CornerRow;
            public float Station, CellArea, HeightScale;
            public bool Unavailable;

            public int Progress
            {
                get
                {
                    if (Edge >= Outline.Length)
                        return 94 + math.min(3, 4 * Corner / Outline.Length);
                    float distance = math.distance(Outline[Edge], Outline[(Edge + 1) % Outline.Length]);
                    float edgeFraction = distance > 0f ? math.saturate(Station / distance) : 0f;
                    return 90 + math.min(3, (int)(4 * (Edge + edgeFraction) / Outline.Length));
                }
            }

            public GradeTerrainScan(IReadOnlyList<float3> outline, float run)
            {
                Run = run;
                Outline = new float2[outline.Count];
                Samples = new List<float4>[outline.Count];
                for (int index = 0; index < outline.Count; index++)
                {
                    float2 a = outline[index].xz, b = outline[(index + 1) % outline.Count].xz;
                    Outline[index] = a;
                    Winding += a.x * b.y - a.y * b.x;
                }
                Winding = math.sign(Winding);
            }
        }

        internal string ReadGradingTerrain(Entity site, string draft)
        {
            if (site != m_PlatSite || m_PlatGradeTerrain.Length == 0) return "";
            string prefix = m_PlatSignature.ToString(CultureInfo.InvariantCulture) + ":";
            return draft.StartsWith(prefix, StringComparison.Ordinal) ? m_PlatGradeTerrain : "";
        }

        private bool ReadGradeTerrainStep(GradeTerrainScan scan, Stopwatch frame)
        {
            // The survey is a preview. The engineering review takes a synchronized
            // height sample before construction writes to the terrain.
            var terrain = World.GetOrCreateSystemManaged<TerrainSystem>().GetHeightData(waitForPending: false);
            if (!terrain.isCreated || math.any(terrain.scale <= 0f) || scan.Winding == 0f)
            {
                scan.Unavailable = true;
                return true;
            }
            scan.CellArea = 1f / (terrain.scale.x * terrain.scale.z);
            scan.HeightScale = terrain.scale.y;
            if (scan.CornerHeights == null)
            {
                scan.GridOrigin = -terrain.offset.xz;
                scan.GridStep = 1f / terrain.scale.xz;
                scan.CornerHeights = new float[scan.Outline.Length];
                for (int i = 0; i < scan.Outline.Length; i++)
                    scan.CornerHeights[i] = SampleGradeHeight(ref terrain, scan.Outline[i]);
            }
            while (scan.Edge < scan.Outline.Length)
            {
                int edge = scan.Edge;
                float2 a = scan.Outline[edge], b = scan.Outline[(edge + 1) % scan.Outline.Length];
                float length = math.distance(a, b);
                if (length >= .1f)
                {
                    float2 along = (b - a) / length;
                    float2 inward = new float2(-along.y, along.x) * scan.Winding;
                    float end = math.min(length, scan.Station + GradeScanSlice);
                    var samples = scan.Samples[edge] ??= new List<float4>();
                    int before = samples.Count;
                    ReadGradeTerrainSlice(ref terrain, a, along, inward, scan.Station, end, scan.Run, samples);
                    scan.Count += samples.Count - before;
                    scan.Station = end;
                    if (scan.Count > GradeSampleLimit) { scan.Unavailable = true; return true; }
                    if (end < length)
                    {
                        if (frame.Elapsed.TotalMilliseconds >= 1.5) return false;
                        continue;
                    }
                }
                scan.Edge++;
                scan.Station = 0f;
                if (frame.Elapsed.TotalMilliseconds >= 1.5) return false;
            }
            return ReadGradeCornerStep(ref terrain, scan, frame);
        }

        private static float CrossGradeVectors(float2 a, float2 b) => a.x * b.y - a.y * b.x;

        private static bool ReadGradeCornerStep(ref TerrainHeightData terrain, GradeTerrainScan scan, Stopwatch frame)
        {
            while (scan.Corner < scan.Outline.Length)
            {
                int n = scan.Corner, length = scan.Outline.Length;
                float2 node = scan.Outline[n];
                float2 incoming = math.normalizesafe(node - scan.Outline[(n + length - 1) % length]);
                float2 outgoing = math.normalizesafe(scan.Outline[(n + 1) % length] - node);
                float turn = scan.Winding * CrossGradeVectors(incoming, outgoing);
                // At a concave bend neither perpendicular strip samples the inside fan.
                bool innerFan = turn < -.001f && math.dot(incoming,outgoing) >= .7660444f &&
                    math.distance(node,scan.Outline[(n+length-1)%length]) <= 16f &&
                    math.distance(node,scan.Outline[(n+1)%length]) <= 16f;
                if (turn > .001f || innerFan)
                {
                    float2 left = new float2(incoming.y, -incoming.x) * scan.Winding;
                    float2 right = new float2(outgoing.y, -outgoing.x) * scan.Winding;
                    int2 low = math.max(1, (int2)math.floor((node - scan.Run + terrain.offset.xz) * terrain.scale.xz));
                    int2 high = math.min(terrain.resolution.xz - 2,
                        (int2)math.ceil((node + scan.Run + terrain.offset.xz) * terrain.scale.xz));
                    for (; low.y + scan.CornerRow <= high.y; scan.CornerRow++)
                    {
                        if (frame.Elapsed.TotalMilliseconds >= 1.5) return false;
                        int z = low.y + scan.CornerRow;
                        for (int x = low.x; x <= high.x; x++)
                        {
                            float2 point = new float2(x, z) / terrain.scale.xz - terrain.offset.xz;
                            float2 delta = point - node;
                            if (math.lengthsq(delta) > scan.Run * scan.Run) continue;
                            if (innerFan ? math.dot(incoming,delta)<0 || math.dot(outgoing,delta)>0 :
                                scan.Winding * CrossGradeVectors(left, delta) < -.001f ||
                                scan.Winding * CrossGradeVectors(delta, right) < -.001f) continue;
                            float height = SampleGradeHeight(ref terrain, point);
                            if (!math.isfinite(height)) continue;
                            if (scan.CornerGround.Count >= GradeCornerSampleLimit)
                            {
                                // Keep the edge survey usable. An incomplete exterior survey cannot approve a corner.
                                scan.CornerGround.Clear();
                                return true;
                            }
                            scan.CornerGround.Add(new float3(x, z, height));
                        }
                    }
                }
                scan.Corner++;
                scan.CornerRow = 0;
            }
            return true;
        }

        private static void ReadGradeTerrainSlice(ref TerrainHeightData terrain, float2 a, float2 along, float2 inward,
            float start, float end, float run, List<float4> samples)
        {
            float2 first = a + along * start, last = a + along * end;
            float2 extent = math.abs(inward) * run;
            int2 min = math.max(1, (int2)math.floor((math.min(first, last) - extent + terrain.offset.xz) * terrain.scale.xz));
            int2 max = math.min(terrain.resolution.xz - 2,
                (int2)math.ceil((math.max(first, last) + extent + terrain.offset.xz) * terrain.scale.xz));
            for (int z = min.y; z <= max.y; z++)
            {
                float dz = z / terrain.scale.z - terrain.offset.z - a.y;
                float firstX = min.x / terrain.scale.x - terrain.offset.x - a.x;
                float lastX = max.x / terrain.scale.x - terrain.offset.x - a.x;
                if (!ClipGradeRow(along.x, dz * along.y, start, end, ref firstX, ref lastX) ||
                    !ClipGradeRow(inward.x, dz * inward.y, -run, run, ref firstX, ref lastX)) continue;
                float origin = terrain.offset.x + a.x;
                int rowStart = math.max(min.x, (int)math.floor((origin + firstX) * terrain.scale.x));
                int rowEnd = math.min(max.x, (int)math.ceil((origin + lastX) * terrain.scale.x));
                for (int x = rowStart; x <= rowEnd; x++)
                {
                    float2 point = new float2(x, z) / terrain.scale.xz - terrain.offset.xz;
                    float station = math.dot(point - a, along);
                    float inset = math.dot(point - a, inward);
                    if (station < start || station >= end || math.abs(inset) > run) continue;
                    float2 rim = a + station * along;
                    float height = TerrainUtils.ToWorldSpace(ref terrain, terrain.heights[z * terrain.resolution.x + x]);
                    float toeHeight = SampleGradeHeight(ref terrain, rim - 24f * inward);
                    float rimHeight = SampleGradeHeight(ref terrain, rim);
                    if (math.all(math.isfinite(new float3(height, toeHeight, rimHeight))))
                        samples.Add(new float4(station, inset, height - toeHeight, height - rimHeight));
                }
            }
        }

        private static bool ClipGradeRow(float slope, float offset, float low, float high, ref float first, ref float last)
        {
            if (math.abs(slope) < 1e-6f) return offset >= low - .001f && offset <= high + .001f;
            float a = (low - .001f - offset) / slope, b = (high + .001f - offset) / slope;
            first = math.max(first, math.min(a, b));
            last = math.min(last, math.max(a, b));
            return first <= last;
        }

        internal static float InwardCutTaper(float station, float inset, float start, float end, float run) =>
            math.saturate(math.min(station - start, end - station) / 3f) * math.saturate((run - inset) / 4f);

        private static string EncodeGradeTerrain(GradeTerrainScan scan)
        {
            if (scan == null || scan.Unavailable) return "";
            var output = new StringBuilder().Append(FormattableString.Invariant($"[{scan.CellArea:R},{scan.HeightScale:R},["));
            for (int edge = 0; edge < scan.Samples.Length; edge++)
            {
                if (edge != 0) output.Append(',');
                output.Append('[');
                var samples = scan.Samples[edge];
                if (samples != null)
                    foreach (float4 sample in samples)
                    {
                        if (output[output.Length - 1] != '[') output.Append(',');
                        output.Append(sample.x.ToString("R", CultureInfo.InvariantCulture)).Append(',')
                            .Append(sample.y.ToString("R", CultureInfo.InvariantCulture)).Append(',')
                            .Append(sample.z.ToString("R", CultureInfo.InvariantCulture)).Append(',')
                            .Append(sample.w.ToString("R", CultureInfo.InvariantCulture));
                    }
                output.Append(']');
            }
            output.Append(FormattableString.Invariant(
                $"],{{\"origin\":[{scan.GridOrigin.x:R},{scan.GridOrigin.y:R}],\"step\":[{scan.GridStep.x:R},{scan.GridStep.y:R}],\"surveyRun\":{scan.Run:R},\"cornerHeights\":["));
            for (int i = 0; i < scan.CornerHeights.Length; i++)
            {
                if (i != 0) output.Append(',');
                float height = scan.CornerHeights[i];
                output.Append(math.isfinite(height) ? height.ToString("R", CultureInfo.InvariantCulture) : "null");
            }
            output.Append("],\"cornerGround\":[");
            foreach (float3 sample in scan.CornerGround)
            {
                if (output[output.Length - 1] != '[') output.Append(',');
                output.Append(FormattableString.Invariant($"{(int)sample.x},{(int)sample.y},{sample.z:R}"));
            }
            return output.Append("]}]").ToString();
        }
    }
}
