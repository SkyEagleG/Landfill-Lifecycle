#if LANDFILL_PREPARATION_TRIAL
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Game.Areas;
using Game.Simulation;
using Unity.Entities;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    public sealed partial class LandfillPreparationTrial
    {
        private static readonly string[] AdjacentWasteSources =
            { "Shared corner", "First outer corner", "Second outer corner", "First edge body", "Second edge body" };

        private static bool TryReadAdjacentInwardEdges(LandfillPreparationDraft draft, out int first, out int second)
        {
            first = second = -1;
            int count = draft.Choices.Length / 3;
            var active = new List<int>();
            for (int index = 0; index < count; index++)
            {
                int offset = index * 3;
                if (draft.Choices[offset] == 0) continue;
                if (draft.Choices[offset] != 3 || LandfillPreparationSystem.DraftRatio(draft.Choices[offset + 1]) < 2)
                    return false;
                active.Add(index);
            }
            if (active.Count != 2) return false;
            if ((active[0] + 1) % count == active[1])
                (first, second) = (active[0], active[1]);
            else if ((active[1] + 1) % count == active[0])
                (first, second) = (active[1], active[0]);
            return first >= 0;
        }

        private struct AdjacentGrade
        {
            internal int Edge, Ratio;
            internal float Length, Start, End, Run, MinimumLength, OutsideReach;
            internal float2 A, Along, Inward;
            internal bool SharedAtStart, FirstAtNode, LastAtNode;
            internal LandfillInwardCorner First, Last;

            internal int Cut(ref TerrainHeightData terrain, float2 point, float existing, out bool shared, out bool outer)
            {
                shared = outer = false;
                float station = math.dot(point - A, Along);
                float inset = math.dot(point - A, Inward);
                if (station <= Start || station >= End || inset <= .05f || inset >= Run) return 0;
                float first = FirstAtNode ? First.Factor(station, inset) : math.saturate((station - Start) / 3f);
                float last = LastAtNode ? Last.Factor(Length - station, inset) : math.saturate((End - station) / 3f);
                float factor = math.min(first, last) * math.saturate((Run - inset) / 4f);
                if (factor <= 0f) return 0;
                shared = SharedAtStart ? station < First.Reserve : Length - station < Last.Reserve;
                outer = SharedAtStart ? LastAtNode && Length - station < Last.Reserve : FirstAtNode && station < First.Reserve;
                float2 toe = A + station * Along - 24f * Inward;
                float target = TerrainUtils.SampleHeight(ref terrain, AtPhysicalPoint(toe)) + inset / Ratio;
                return (int)math.round(math.max(0f, existing - target) * factor * terrain.scale.y);
            }
        }

        private AdjacentGrade ReadAdjacentGrade(float2[] outline, int edge, float winding,
            LandfillGradingProfile[] profiles, bool sharedAtStart, bool wholePerimeter = false)
        {
            int count = outline.Length;
            float2 previousNode = outline[(edge + count - 1) % count];
            float2 a = outline[edge], b = outline[(edge + 1) % count], nextNode = outline[(edge + 2) % count];
            float length = math.distance(a, b);
            float2 along = (b - a) / length;
            float2 inward = new float2(-along.y, along.x) * winding;
            float2 previous = math.normalizesafe(a - previousNode), next = math.normalizesafe(nextNode - b);
            int ratio = LandfillPreparationSystem.DraftRatio(m_ApprovedTimedDraft.Choices[edge * 3 + 1]);
            LandfillPreparationSystem.ReadGradingEdgeRange(m_ApprovedTimedDraft.Choices[edge * 3 + 2], length, out float start, out float end);
            bool firstAtNode = start < .01f, lastAtNode = end > length - .01f;
            Require(sharedAtStart ? firstAtNode : lastAtNode, $"Edge {edge + 1} stops short of the shared landfill area node.");
            Require(LandfillPreparationSystem.ReadInwardGradeRise(profiles, edge, start, end, out float rise),
                $"Edge {edge + 1} needs a surveyed rise.");
            float run = rise * ratio;
            Require(run <= LandfillPreparationSystem.MaxGradeRun, $"Edge {edge + 1} exceeds the physical preview run limit.");
            LandfillInwardCorner first = default, last = default;
            Require((!firstAtNode || LandfillInwardCorner.TryCreate(along, inward, new float2(-previous.y, previous.x) * winding, run, out first)) &&
                (!lastAtNode || LandfillInwardCorner.TryCreate(-along, inward, new float2(-next.y, next.x) * winding, run, out last)),
                $"Edge {edge + 1} does not have a stable corner transition.");
            float minimum = (firstAtNode ? first.Reserve : 3f) + (lastAtNode ? last.Reserve : 3f) + 3f;
            Require(end - start > minimum, $"Edge {edge + 1} requires more than {minimum:F2} m along the edge.");
            float outsideReach = wholePerimeter ? 0f : sharedAtStart && lastAtNode ? LandfillInwardCorner.AlongNeighbor(next, inward, run) :
                !sharedAtStart && firstAtNode ? LandfillInwardCorner.AlongNeighbor(-previous, inward, run) : 0f;
            Require(outsideReach < (sharedAtStart ? math.distance(b, nextNode) : math.distance(a, previousNode)),
                $"Edge {edge + 1} extends past its ungraded neighbor.");
            return new AdjacentGrade { Edge = edge, Ratio = ratio, Length = length, Start = start, End = end, Run = run,
                MinimumLength = minimum, OutsideReach = outsideReach, A = a, Along = along, Inward = inward,
                SharedAtStart = sharedAtStart, FirstAtNode = firstAtNode, LastAtNode = lastAtNode, First = first, Last = last };
        }

        private void PlanAdjacentRatioWork(float2[] outline)
        {
            Require(TryReadAdjacentInwardEdges(m_ApprovedTimedDraft, out int firstEdge, out int secondEdge) &&
                !EntityManager.HasBuffer<LandfillGradingSubsection>(m_Facility),
                "The adjacent-corner trial needs one approved grade per adjacent edge.");
            float winding = math.sign(outline.Select((point, index) =>
                math.cross(new float3(point, 0f), new float3(outline[(index + 1) % outline.Length], 0f)).z).Sum());
            var profiles = m_Preparation.ReadSurveyGradeProfiles(m_Facility);
            var first = ReadAdjacentGrade(outline, firstEdge, winding, profiles, sharedAtStart: false);
            var second = ReadAdjacentGrade(outline, secondEdge, winding, profiles, sharedAtStart: true);
            Require(math.dot(first.Along, second.Inward) < -.05f, "The adjacent inward test requires a convex shared corner.");
            float angle = math.degrees(math.acos(math.clamp(math.dot(-first.Along, second.Along), -1f, 1f)));
            var distances = new List<string> { "edge,ratio,selectedStartM,selectedEndM,minimumAlongM,inwardRunM,sharedReserveM,unchangedFaceReachM" };
            foreach (var grade in new[] { first, second })
                distances.Add(FormattableString.Invariant($"{grade.Edge + 1},1:{grade.Ratio},{grade.Start:F3},{grade.End:F3},{grade.MinimumLength:F3},{grade.Run:F3},{(grade.SharedAtStart ? grade.First.Reserve : grade.Last.Reserve):F3},{grade.OutsideReach:F3}"));
            File.WriteAllLines(Output("adjacent-minimum-distances.csv"), distances);
            Log($"ADJACENT_CORNER_GEOMETRY firstEdge={firstEdge + 1} secondEdge={secondEdge + 1} sharedNode={secondEdge + 1} angleDeg={angle:F2}");

            var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
            var water = m_PhysicalWater.GetSurfaceData(out var readyWater);
            readyWater.Complete();
            Require(terrain.isCreated && terrain.scale.y > 0 && water.isCreated && water.hasDepths,
                "Terrain or water sampling is unavailable.");
            var nodes = EntityManager.GetBuffer<Node>(m_WasteArea, true);
            var triangles = EntityManager.GetBuffer<Triangle>(m_WasteArea, true);
            var bounds = new[] { first, second }.SelectMany(grade =>
            {
                float2 a = grade.A + grade.Along * grade.Start, b = grade.A + grade.Along * grade.End;
                return new[] { a, b, a + grade.Inward * grade.Run, b + grade.Inward * grade.Run };
            }).ToArray();
            int2 lo = PhysicalPixel(ref terrain, bounds.Aggregate(math.min)) - 1;
            int2 hi = PhysicalPixel(ref terrain, bounds.Aggregate(math.max)) + 1;
            var patches = new List<RatioPatch>();
            m_CornerCutRegions = new Dictionary<int2, int>();
            var unitsByRegion = new int[AdjacentWasteSources.Length];
            int overlap = 0;
            for (int z = lo.y; z <= hi.y; z += 24)
            for (int x = lo.x; x <= hi.x; x += 24)
            {
                var origin = new int2(x, z);
                var patch = ReadRatioPatch(ref terrain, origin, math.min(origin + 23, hi));
                bool changed = false;
                for (int index = 0; index < patch.Before.Length; index++)
                {
                    float2 point = RatioPatchPoint(ref terrain, patch, index);
                    int left = first.Cut(ref terrain, point, patch.ComposedBefore[index], out bool firstShared, out bool firstOuter);
                    int right = second.Cut(ref terrain, point, patch.ComposedBefore[index], out bool secondShared, out bool secondOuter);
                    int units = math.max(left, right);
                    if (units <= 0 || !AreaUtils.IntersectArea(AtPhysicalPoint(point), .02f, nodes, triangles)) continue;
                    Require(WaterUtils.SampleDepth(ref water, AtPhysicalPoint(point)) < .05f && units <= patch.Before[index],
                        "The shared-corner cut reached wet ground or the native height limit.");
                    // The lower of the proposed finished heights wins. An overlapping cell is cut and counted once.
                    bool sharedPixel = left > 0 && right > 0;
                    int region = sharedPixel || left > 0 && firstShared || right > 0 && secondShared ? 0 :
                        left > 0 ? (firstOuter ? 1 : 3) : (secondOuter ? 2 : 4);
                    if (sharedPixel) overlap++;
                    unitsByRegion[region] = checked(unitsByRegion[region] + units);
                    m_CornerCutRegions.Add(RatioPixel(patch, index), region);
                    patch.After[index] -= (ushort)units;
                    changed = true;
                }
                if (changed) patches.Add(patch);
            }
            Require(overlap > 0 && unitsByRegion[0] > 0 && unitsByRegion[3] > 0 && unitsByRegion[4] > 0,
                "The survey could not produce a measurable shared cut and two distinct edge cuts.");
            Log($"ADJACENT_CORNER_UNION sharedPixels={overlap} uniqueCutPixels={m_CornerCutRegions.Count}");
            FinishMultiEdgePlan(outline, ref terrain, ref water, nodes, triangles, patches, unitsByRegion, AdjacentWasteSources);
        }

        private void FinishMultiEdgePlan(float2[] outline, ref TerrainHeightData terrain, ref WaterSurfaceData<SurfaceWater> water,
            DynamicBuffer<Node> nodes, DynamicBuffer<Triangle> triangles, List<RatioPatch> patches,
            int[] unitsByRegion, string[] sources)
        {
            var receivers = new List<(LandfillGradingMound Mound, RatioPatch Patch, double[] Weights)>();
            foreach (var mound in EntityManager.GetBuffer<LandfillGradingMound>(m_Facility, true))
            {
                Require(LandfillGradingFootprints.MoundFits(outline, mound.Center, mound.Radius),
                    "A receiving mound no longer meets its landfill boundary clearance.");
                var patch = ReadRatioPatch(ref terrain, mound.Center - mound.Radius, mound.Center + mound.Radius);
                var weights = new double[patch.Before.Length];
                for (int index = 0; index < weights.Length; index++)
                {
                    float2 point = RatioPatchPoint(ref terrain, patch, index);
                    weights[index] = math.max(0f, 1f - math.distance(mound.Center, point) / mound.Radius);
                    if (weights[index] == 0d) continue;
                    Require(!m_CornerCutRegions.ContainsKey(RatioPixel(patch, index)) &&
                        AreaUtils.IntersectArea(AtPhysicalPoint(point), .02f, nodes, triangles) &&
                        WaterUtils.SampleDepth(ref water, AtPhysicalPoint(point)) < .05f,
                        "A receiving mound overlaps a cut or reaches beyond the dry landfill.");
                }
                receivers.Add((mound, patch, weights));
            }
            int[] fill = AllocateCornerWaste(receivers, unitsByRegion, terrain.scale, sources);
            for (int i = 0; i < receivers.Count; i++)
            {
                var receiver = receivers[i];
                DistributeRatioMound(receiver.Patch, receiver.Weights, fill[i], receiver.Mound.Radius, terrain.scale.y);
                patches.Add(receiver.Patch);
            }
            CommitMultiEdgePlan(outline, ref terrain, patches, unitsByRegion, receivers.Select(receiver => receiver.Mound).ToArray());
        }

        private void CommitMultiEdgePlan(float2[] outline, ref TerrainHeightData terrain, List<RatioPatch> patches,
            int[] unitsByRegion, LandfillGradingMound[] mounds)
        {
            ComposeRatioPatches(patches, ref terrain, divided: true);
            m_RatioCutUnits = unitsByRegion.Sum();
            m_RatioPatches = patches.ToArray();
            m_RatioMounds = mounds;
            m_RatioPlannedLotStorage = EntityManager.GetComponentData<Storage>(m_WasteArea).m_Amount;
            m_RatioCheckedLotStorage = m_RatioRollingBack = m_RatioRetried = false;
            m_PerimeterProtectionRecovery = false;
            if (m_PerimeterCornerTrial && TestPerimeterCurveCorrector())
                CapturePerimeterGroundSupports(ref terrain);
            m_RatioAdjustments = 0;
            m_RatioBeforeAdjustment = null;
            m_RatioGradeFailure = null;
            m_TimedSections = Array.Empty<LandfillTimedSection>();
            File.WriteAllLines(Output("protected-timed.txt"), ReadTimedProtected());
            RecordTimedGaps(outline, verify: false);
            AdvanceMultiEdgeStage(TimedPreparationStage.Surveyed);
        }

        private void AdvanceMultiEdgeStage(TimedPreparationStage stage)
        {
            if (m_ApprovedCornerFinish)
            {
                Require(m_Simulation.selectedSpeed == 0f, "Pause the disposable corner survey before timed placement.");
                int seconds = stage switch
                {
                    TimedPreparationStage.Surveyed => 20,
                    TimedPreparationStage.Graded => 30,
                    _ => 10
                };
                m_TimedLastTick = m_Simulation.frameIndex;
                CommitTimedStage(stage, remainingTicks: 0);
                m_CornerPhaseReadyAt = DateTime.UtcNow.AddSeconds(seconds);
                m_CheckFrame = UnityEngine.Time.frameCount + 8;
                m_Step = Step.TimedWork;
                Log($"CORNER_TIMED_STAGE stage={stage} pausedSeconds={seconds}");
                return;
            }
            if (!m_PerimeterCornerTrial)
            {
                CommitTimedStage(stage);
                ResumeTimedClock();
                return;
            }
            Require(m_Simulation.selectedSpeed == 0f, "Pause the all-edge terrain calibration to preserve its sampled baseline.");
            CommitTimedStage(stage, remainingTicks: 0);
            m_CheckFrame = UnityEngine.Time.frameCount + 8;
            m_Step = Step.TimedWork;
            Log($"PERIMETER_PAUSED_STAGE stage={stage}");
        }
    }
}
#endif
