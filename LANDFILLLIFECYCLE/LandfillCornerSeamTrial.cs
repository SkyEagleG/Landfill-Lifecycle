#if LANDFILL_PREPARATION_TRIAL
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Colossal.Mathematics;
using Game.Common;
using Game.Net;
using Game.Simulation;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

namespace LANDFILLLIFECYCLE
{
    public sealed partial class LandfillPreparationTrial
    {
        private const float SeamStation = 170f;
        private const float SeamHalfLength = 20f;
        private const float SeamInside = 16f;
        private const float SeamOutside = 8f;
        private const float SeamMaxRise = 15f;
        private const float SeamMaxDepression = .85f;
        private readonly struct SeamSection
        {
            internal readonly int Edge;
            internal readonly float2 Start, Along, Across;
            internal readonly float From, To;

            internal SeamSection(int edge, float2 start, float2 along, float2 across, float from, float to)
            { Edge = edge; Start = start; Along = along; Across = across; From = from; To = to; }

            internal float2 Point(float station, float offset) => Start + Along * station + Across * offset;
            internal float Station(float2 point) => math.dot(Along, point - Start);
            internal float EndDistance(float station) => math.min(station - From, To - station);
        }

        private SeamSection[] m_Seams;
        private readonly Dictionary<int2, int> m_SeamCellEdges = new Dictionary<int2, int>();
        private bool m_SeamComplete;
        private bool TestSeamsBeforeCapping => File.Exists(Output("corner-seam-before-capping.txt"));
        private bool m_CornerSeamWritten, m_SavingCornerSeam;
        private float m_SeamBefore;
        private uint m_SeamFrame;
        private int m_SeamCorrections;
        private double m_SeamFill;

        private void LocateCornerSeam()
        {
            var outline = EntityManager.GetBuffer<LandfillPreparationOutline>(m_Facility, true);
            Require(FullCornerCapacity && outline.Length == 4 && m_PreviewCorner.Node == 3,
                "The seam pilot requires the verified full-capacity Corner 4 copy.");
            var choices = EntityManager.GetComponentData<LandfillPreparationDraft>(m_Facility).Choices;
            var seams = new List<SeamSection>();
            for (int edge = 2; edge <= (TestSeamsBeforeCapping ? 3 : 2); edge++)
            {
                float2 start = outline[edge].Position.xz;
                float2 direction = outline[(edge + 1) % outline.Length].Position.xz - start;
                float length = math.length(direction);
                float2 along = direction / length;
                float2 normal = new float2(along.y, -along.x);
                float2 inside = outline[(edge + 3) % outline.Length].Position.xz - start;
                float2 across = math.dot(normal, inside) < 0 ? normal : -normal;
                float from = SeamStation - SeamHalfLength, to = SeamStation + SeamHalfLength;
                if (TestSeamsBeforeCapping)
                {
                    Require(choices[edge * 3] == 2, $"Edge {edge + 1} has no saved outward grade.");
                    LandfillPreparationSystem.ReadGradingEdgeRange(choices[edge * 3 + 2], length, out from, out to);
                    // Leave the reserved node and its interpolated ground samples intact.
                    if (edge == 2) to = math.min(to, length - 14f);
                    else from = math.max(from, 14f);
                }
                Require(from >= 5f && to <= length - 5f && to - from >= 26f,
                    $"The seam on Edge {edge + 1} cannot clear the corner or leave room to blend.");
                seams.Add(new SeamSection(edge, start, along, across, from, to));
            }
            m_Seams = seams.ToArray();
        }

        private void BeginCornerSeamSurvey()
        {
            LocateCornerSeam();
            Require(m_Preparation.QueuePhysicalPlatSurvey(m_Facility, m_WasteArea,
                protectBelowSurfaces: true, ignoreSelectedCommittedCover: true),
                "The protected-site survey could not start.");
            m_SeamFrame = m_Simulation.frameIndex;
            m_Deadline = DateTime.UtcNow.AddSeconds(45);
            m_Step = Step.CornerSeamSurvey;
        }

        private float SeamHeight(ref TerrainHeightData terrain, SeamSection section, float station, float offset) =>
            TerrainUtils.SampleHeight(ref terrain, AtPhysicalPoint(section.Point(station, offset)));

        private void PlanCornerSeam()
        {
            Require(DateTime.UtcNow < m_Deadline && m_Simulation.frameIndex == m_SeamFrame,
                "The paused seam survey did not finish on the same simulation frame.");
            if (m_Preparation.PlatSurveyProgress > 0) return;
            var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
            var water = m_PhysicalWater.GetSurfaceData(out var ready);
            ready.Complete();
            Require(terrain.isCreated && water.isCreated && water.hasDepths,
                "The seam needs live terrain and water samples.");
            var blocks = new HashSet<int2>();
            foreach (var section in m_Seams)
            {
                var limits = new[] {
                    section.Point(section.From, -SeamInside), section.Point(section.To, -SeamInside),
                    section.Point(section.From, SeamOutside), section.Point(section.To, SeamOutside)
                };
                int2 lo = PhysicalPixel(ref terrain, limits.Aggregate((a, b) => math.min(a, b))) - 1;
                int2 hi = PhysicalPixel(ref terrain, limits.Aggregate((a, b) => math.max(a, b))) + 1;
                for (int x = 1 + (lo.x - 1) / 24 * 24; x <= hi.x; x += 24)
                    for (int y = 1 + (lo.y - 1) / 24 * 24; y <= hi.y; y += 24)
                        blocks.Add(new int2(x, y));
            }
            var patches = new List<RatioPatch>();
            m_SeamBefore = MeasureSeam(ref terrain, "before");
            Require(m_SeamBefore > 3f, "The saved canyon was not reproduced.");
            float clearance = math.length(.5f / terrain.scale.xz);
            int changed = 0;
            m_SeamCellEdges.Clear();
            foreach (var block in blocks.OrderBy(point => point.x).ThenBy(point => point.y))
            {
                var patch = ReadRatioPatch(ref terrain, block, math.min(block + 23, terrain.resolution.xz - 2));
                int touched = 0;
                for (int index = 0; index < patch.After.Length; index++)
                {
                    float2 point = RatioPatchPoint(ref terrain, patch, index);
                    int rise = 0, edge = -1;
                    foreach (var section in m_Seams)
                    {
                        float station = section.Station(point);
                        float offset = math.dot(section.Across, point - section.Start);
                        float end = section.EndDistance(station);
                        if (end <= 0 || offset <= -SeamInside || offset >= SeamOutside) continue;
                        float inner = SeamHeight(ref terrain, section, station, -SeamInside);
                        float outer = SeamHeight(ref terrain, section, station, SeamOutside);
                        float target = math.lerp(inner, outer, (offset + SeamInside) / (SeamInside + SeamOutside));
                        float taper = math.smoothstep(0, 1, math.saturate(end / 9f));
                        int proposed = (int)math.round(math.max(0, target - patch.ComposedBefore[index]) * taper * terrain.scale.y);
                        if (proposed <= rise) continue;
                        rise = proposed;
                        edge = section.Edge;
                    }
                    if (rise == 0) continue;
                    Require(rise <= SeamMaxRise * terrain.scale.y && patch.Before[index] + rise <= ushort.MaxValue,
                        "The fitted join exceeds the bounded rise allowed for this test.");
                    Require(m_Preparation.PhysicalPerimeterCellClear(m_Facility, point, clearance, out string obstacle),
                        $"The seam adjustment intersects protected ground at {point}. {obstacle}");
                    Require(WaterUtils.SampleDepth(ref water, AtPhysicalPoint(point)) < .05f,
                        $"The seam touches live water at {point}.");
                    patch.After[index] += (ushort)rise;
                    m_SeamCellEdges.Add(RatioPixel(patch, index), edge);
                    touched++;
                }
                if (touched == 0) continue;
                patch.PlannedAfter = (ushort[])patch.After.Clone();
                patches.Add(patch);
                changed += touched;
            }
            Require(changed >= 8, "Too few height samples would close the canyon.");
            m_RatioPatches = patches.ToArray();
            m_CornerSeamWritten = true;
            WriteRatioPatches(graded: true);
            Log($"CORNER_SEAM_PLAN sections={m_Seams.Length} cells={changed} canyonBeforeM={m_SeamBefore:F3}");
            m_CheckFrame = UnityEngine.Time.frameCount + 24;
            m_Deadline = DateTime.UtcNow.AddSeconds(30);
            m_Step = Step.CornerSeamVerify;
        }

        private void VerifyCornerSeam()
        {
            Require(DateTime.UtcNow < m_Deadline && m_Simulation.frameIndex == m_SeamFrame,
                "The paused verification changed simulation frame or timed out.");
            var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
            double cellArea = 1d / (terrain.scale.x * terrain.scale.z);
            m_SeamFill = 0;
            float after = MeasureSeam(ref terrain, "after");
            var byEdge = new Dictionary<int, double>();
            int changed = 0;
            foreach (var patch in m_RatioPatches)
            {
                SelectRatioPatch(patch);
                Require(ReadPhysicalRaw().SequenceEqual(patch.After), "The game did not keep the intended base terrain write.");
                float[] observed = ReadPhysicalHeights(ref terrain);
                for (int i = 0; i < observed.Length; i++)
                {
                    if (!m_SeamCellEdges.TryGetValue(RatioPixel(patch, i), out int edge)) continue;
                    double measured = (observed[i] - patch.ComposedBefore[i]) * cellArea;
                    byEdge.TryGetValue(edge, out double total);
                    byEdge[edge] = total + measured;
                    m_SeamFill += measured;
                    if (after <= SeamMaxDepression || m_SeamCorrections >= 2) continue;
                    float target = patch.ComposedBefore[i] + (patch.PlannedAfter[i] - patch.Before[i]) / terrain.scale.y;
                    int correction = (int)math.round((target - observed[i]) * terrain.scale.y);
                    if (correction == 0) continue;
                    int next = patch.After[i] + correction;
                    Require(next >= patch.Before[i] && next <= ushort.MaxValue && next - patch.Before[i] <= SeamMaxRise * terrain.scale.y,
                        "Native landfill composition resisted a bounded seam correction.");
                    patch.After[i] = (ushort)next;
                    changed++;
                }
            }
            if (changed > 0)
            {
                m_SeamCorrections++;
                WriteRatioPatches(graded: true);
                m_CheckFrame = UnityEngine.Time.frameCount + 24;
                Log($"CORNER_SEAM_CORRECTION pass={m_SeamCorrections} cells={changed}");
                return;
            }
            Require(after <= SeamMaxDepression,
                $"The fitted test strip retains a {after:F3} m depression. The canyon was not closed.");
            Log($"CORNER_SEAM_VERIFIED beforeM={m_SeamBefore:F3} afterM={after:F3} addedVolumeM3={m_SeamFill:F3} corrections={m_SeamCorrections}");
            RefitCornerSeamFence(ref terrain);
            if (TestSeamsBeforeCapping)
            {
                var quote = EntityManager.GetBuffer<LandfillGradingTopsoil>(m_Facility);
                foreach (var entry in byEdge)
                {
                    int location = entry.Key + 1;
                    int index = -1;
                    for (int i = 0; i < quote.Length; i++)
                        if (quote[i].Location == location) { index = i; break; }
                    Require(index >= 0 && entry.Value > 0, $"Edge {location} has no matching outward soil quote.");
                    var line = quote[index];
                    line.Volume += entry.Value;
                    quote[index] = line;
                    Log($"CORNER_SEAM_SOIL edge={location} addedM3={entry.Value:F3} updatedM3={line.Volume:F3}");
                }
                m_SeamComplete = true;
            }
            WriteRatioTerrainComparison(observed: true);
            m_SavingCornerSeam = !TestSeamsBeforeCapping;
            m_Step = Step.CornerPlacementVerification;
            m_CheckFrame = UnityEngine.Time.frameCount + 20;
        }

        private void RefitCornerSeamFence(ref TerrainHeightData terrain)
        {
            var holds = EntityManager.GetBuffer<LandfillCornerFenceHold>(m_WasteArea, true);
            Require(holds.Length == 1, "The seam needs exactly one verified replacement route.");
            var hold = holds[0];
            var lanes = hold.Replacements.ToArray();
            var routes = new Dictionary<int, List<Bezier4x3>>();
            foreach (var section in m_Seams)
            {
                int span = section.Edge == 2 ? 0 : lanes.Length - 1;
                routes.Add(span, FitCornerSeamFlank(ref terrain, lanes[span], section));
            }
            int routeCount = lanes.Length - routes.Count + routes.Values.Sum(route => route.Count);
            Require(routeCount <= hold.Replacements.Capacity, "The refitted fence exceeds the saved route capacity.");
            var occupied = new HashSet<int>();
            foreach (var reference in EntityManager.GetBuffer<SubLane>(m_WasteArea, true))
            {
                if (!EntityManager.HasComponent<Lane>(reference.m_SubLane)) continue;
                var lane = EntityManager.GetComponentData<Lane>(reference.m_SubLane);
                occupied.Add(lane.m_StartNode.GetLaneIndex());
                occupied.Add(lane.m_MiddleNode.GetLaneIndex());
                occupied.Add(lane.m_EndNode.GetLaneIndex());
            }
            int need = routes.Values.Sum(route => route.Count) * 3;
            int pathNode = 64000;
            while (pathNode + need < ushort.MaxValue && Enumerable.Range(pathNode, need).Any(occupied.Contains))
                pathNode += need;
            Require(pathNode + need < ushort.MaxValue, "No unused fence path nodes remain for the refit.");

            var curves = new List<Bezier4x3>(routeCount);
            hold.Replacements.Clear();
            for (int i = 0; i < lanes.Length; i++)
            {
                Entity lane = lanes[i];
                if (routes.TryGetValue(i, out var route))
                {
                    foreach (var curve in route)
                    {
                        hold.Replacements.Add(CloneTimedFence(lane, m_WasteArea, m_PreviewCorner.Node, curves.Count,
                            curve, firstPathNode: pathNode));
                        curves.Add(curve);
                        pathNode += 3;
                    }
                    EntityManager.AddComponent<Deleted>(lane);
                    continue;
                }
                EntityManager.SetComponentData(lane,
                    new LandfillTimedFencePiece { Section = m_PreviewCorner.Node, Span = curves.Count });
                hold.Replacements.Add(lane);
                curves.Add(m_CornerPlacementCurves[i]);
            }
            var savedRoute = EntityManager.GetBuffer<LandfillCornerFenceHold>(m_WasteArea);
            savedRoute[0] = hold;
            m_CornerPlacementCurves = curves.ToArray();
            File.WriteAllLines(Output("corner-placement-fence.txt"), curves.Select(DescribeFenceCurve));
            Log($"CORNER_SEAM_FENCE_REFIT originalSpans={lanes.Length} newSpans={curves.Count} sameHorizontalRoute=True");
        }

        private List<Bezier4x3> FitCornerSeamFlank(ref TerrainHeightData terrain, Entity flank, SeamSection section)
        {
            var original = EntityManager.GetComponentData<Curve>(flank).m_Bezier;
            float start = section.Station(original.a.xz), end = section.Station(original.d.xz);
            float first = math.max(start + 1f, section.From - 6f);
            float last = math.min(end - 1f, section.To + 6f);
            Require(start < first && first < last && last < end, "The saved stock-aligned flank cannot be safely refit.");

            var stations = new List<float> { start, first };
            float interval = TestSeamsBeforeCapping ? 5f : 3f;
            for (float station = first + interval; station < last; station += interval) stations.Add(station);
            stations.Add(last);
            stations.Add(end);
            var route = new List<Bezier4x3>();
            for (int i = 1; i < stations.Count; i++)
            {
                float from = (stations[i - 1] - start) / (end - start), to = (stations[i] - start) / (end - start);
                // Project the stations onto the original cubic. This keeps each control
                // point on the old horizontal route even if its parameter spacing is uneven.
                from = CornerSeamFlankParameter(original, section, stations[i - 1], from);
                to = CornerSeamFlankParameter(original, section, stations[i], to);
                var span = MathUtils.Cut(original, new Bounds1(from, to));
                span.a = RefitSeamPoint(ref terrain, section, span.a);
                span.b = RefitSeamPoint(ref terrain, section, span.b);
                span.c = RefitSeamPoint(ref terrain, section, span.c);
                span.d = RefitSeamPoint(ref terrain, section, span.d);
                if (route.Count != 0) Require(math.distance(route[route.Count - 1].d, span.a) < .005f,
                    "A refitted fence span does not meet its neighbor.");
                route.Add(span);
            }
            Require(math.distance(route[0].a, original.a) < .005f &&
                math.distance(route[route.Count - 1].d, original.d) < .005f, "The refit changed the route endpoints.");
            return route;
        }

        private float CornerSeamFlankParameter(Bezier4x3 curve, SeamSection section, float station, float initial)
        {
            if (initial <= 0 || initial >= 1) return math.saturate(initial);
            float low = 0, high = 1;
            for (int i = 0; i < 24; i++)
            {
                float midpoint = (low + high) * .5f;
                float at = section.Station(MathUtils.Position(curve, midpoint).xz);
                if (at < station) low = midpoint;
                else high = midpoint;
            }
            return (low + high) * .5f;
        }

        private float3 RefitSeamPoint(ref TerrainHeightData terrain, SeamSection section, float3 point)
        {
            float blend = math.smoothstep(0, 1, math.saturate(section.EndDistance(section.Station(point.xz)) / 6f));
            if (blend > 0) point.y = math.lerp(point.y, TerrainUtils.SampleHeight(ref terrain, point), blend);
            return point;
        }

        private float MeasureSeam(ref TerrainHeightData terrain, string label)
        {
            var rows = new List<string> { "edge,stationM,offsetM,composedM,betweenBanksM,depressionM" };
            float worst = 0;
            foreach (var section in m_Seams)
            {
                float first = TestSeamsBeforeCapping ? section.From + 13 : 166f;
                float last = TestSeamsBeforeCapping ? section.To - 13 : 174f;
                for (float station = first; station <= last; station += 4f)
                {
                    float inner = SeamHeight(ref terrain, section, station, -SeamInside);
                    float outer = SeamHeight(ref terrain, section, station, SeamOutside);
                    for (int offset = -(int)SeamInside; offset <= SeamOutside; offset++)
                    {
                        float actual = SeamHeight(ref terrain, section, station, offset);
                        float line = math.lerp(inner, outer, (offset + SeamInside) / (SeamInside + SeamOutside));
                        float depression = line - actual;
                        worst = math.max(worst, depression);
                        rows.Add(FormattableString.Invariant($"{section.Edge + 1},{station:F3},{offset},{actual:F5},{line:F5},{depression:F5}"));
                    }
                }
            }
            File.WriteAllLines(Output($"corner-seam-{label}.csv"), rows);
            return worst;
        }

        private void ReadCornerSeamAfterReload()
        {
            LocateCornerSeam();
            var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
            float hollow = MeasureSeam(ref terrain, "reload");
            Require(hollow <= SeamMaxDepression, $"A {hollow:F3} m depression returned after reload.");
            Log($"CORNER_SEAM_RELOAD trenchM={hollow:F3} closed=True");
        }
    }
}
#endif
