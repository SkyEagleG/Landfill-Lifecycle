#if LANDFILL_PREPARATION_TRIAL
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Game.Areas;
using Game.Common;
using Game.Simulation;
using Unity.Entities;
using Unity.Mathematics;
using UTime = UnityEngine.Time;

namespace LANDFILLLIFECYCLE
{
    public sealed partial class LandfillPreparationTrial
    {
        private const float CornerDesignHeightTolerance = .50f;

        private sealed class RatioPatch
        {
            public int2 Min, Size;
            public ushort[] Before, After, PlannedAfter;
            public float[] ComposedBefore;
        }

        private sealed class RatioCompositionException : InvalidOperationException
        {
            internal readonly Dictionary<int2, (float Planned, float Observed)> Differences;

            public RatioCompositionException(string message, Dictionary<int2, (float Planned, float Observed)> differences) : base(message)
            {
                Differences = differences;
            }
        }

        private bool m_TimedRatio, m_TimedRatioFixture, m_TimedRatioQuote, m_TimedRatioReload, m_TimedRatioReplay;
        private RatioPatch[] m_RatioPatches;
        private LandfillGradingMound[] m_RatioMounds;
        private int m_RatioCutUnits;
        private Dictionary<int2, int> m_CornerCutRegions;
        private Dictionary<int2, (int Region, float Inset, float Distance)> m_CornerFaceSamples;
        private int m_RatioPlannedLotStorage;
        private bool m_RatioCheckedLotStorage;
        private bool m_RatioRollingBack, m_RatioRetried;
        private int m_RatioAdjustments;
        private Dictionary<int2, (float Planned, float Observed)> m_RatioBeforeAdjustment;
        private InvalidOperationException m_RatioGradeFailure;
        private bool m_PerimeterProtectionRecovery;
        private Entity m_LastRatioCover;
        private DateTime m_GradeCompositionDeadline;

        private void PlanTimedRatioWork()
        {
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            var outline = EntityManager.GetBuffer<LandfillPreparationOutline>(m_Facility, true)
                .AsNativeArray().ToArray().Select(node => node.Position.xz).ToArray();
            if (IsMixedCornerTrial)
            {
                PlanMixedCornerWork(outline);
                return;
            }
            if (m_PerimeterCornerTrial)
            {
                PlanPerimeterRatioWork(outline);
                return;
            }
            if (m_AdjacentCornerTrial)
            {
                PlanAdjacentRatioWork(outline);
                return;
            }
            int edge = Enumerable.Range(0, outline.Length).Single(index => m_ApprovedTimedDraft.Choices[index * 3] == 3);
            var profiles = m_Preparation.ReadSurveyGradeProfiles(m_Facility);
            var primary = new LandfillGradingSubsection { Edge = edge,
                Width = m_ApprovedTimedDraft.Choices[edge * 3 + 1], Range = m_ApprovedTimedDraft.Choices[edge * 3 + 2] };
            foreach (var mound in EntityManager.GetBuffer<LandfillGradingMound>(m_Facility, true))
            {
                Require(mound.Edge == edge, "The approved receiving layout changed.");
                primary.Mounds.Add(mound.Millimetres);
            }
            Require(primary.Mounds.Length == LandfillPreparationSystem.DraftMoundCount(primary.Width),
                "The approved receiving layout changed.");
            var sections = new List<LandfillGradingSubsection> { primary };
            if (EntityManager.HasBuffer<LandfillGradingSubsection>(m_Facility))
                foreach (var section in EntityManager.GetBuffer<LandfillGradingSubsection>(m_Facility, true))
                    sections.Add(section);
            bool protectCorners = sections.Count > 1 || primary.Range / 6 == 0;
            bool tiled = protectCorners;
            var mounds = new List<LandfillGradingMound>();
            var patches = new List<RatioPatch>();
            float2 a = outline[edge], b = outline[(edge + 1) % outline.Length];
            float length = math.distance(a, b);
            float winding = 0f;
            for (int i = 0; i < outline.Length; i++)
            {
                float2 p = outline[i], q = outline[(i + 1) % outline.Length];
                winding += p.x * q.y - q.x * p.y;
            }
            float2 along = (b - a) / length;
            float2 inward = new float2(-along.y, along.x) * math.sign(winding);
            m_CornerCutRegions = m_CornerTrial ? new Dictionary<int2, int>() : null;
            m_CornerFaceSamples = m_CornerTrial ? new Dictionary<int2, (int, float, float)>() : null;
            var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
            var water = m_PhysicalWater.GetSurfaceData(out var readyWater);
            readyWater.Complete();
            Require(terrain.isCreated && terrain.scale.y > 0f && water.isCreated && water.hasDepths,
                "Terrain or water sampling is unavailable.");
            var nodes = EntityManager.GetBuffer<Node>(m_WasteArea, true);
            var triangles = EntityManager.GetBuffer<Triangle>(m_WasteArea, true);
            m_RatioPlannedLotStorage = EntityManager.GetComponentData<Storage>(m_WasteArea).m_Amount;
            m_RatioCheckedLotStorage = false;
            m_RatioRollingBack = m_RatioRetried = false;
            m_RatioAdjustments = 0;
            m_RatioBeforeAdjustment = null;
            m_RatioGradeFailure = null;

            m_RatioCutUnits = 0;
            for (int sectionIndex = 0; sectionIndex < sections.Count; sectionIndex++)
            {
                var section = sections[sectionIndex];
                int ratio = LandfillPreparationSystem.DraftRatio(section.Width);
                LandfillPreparationSystem.ReadGradingEdgeRange(section.Range, length, out float start, out float end);
                if (protectCorners && !m_CornerTrial)
                {
                    start = math.max(start, LandfillGradingSubsection.CornerSetback);
                    end = math.min(end, length - LandfillGradingSubsection.CornerSetback);
                }
                Require(LandfillPreparationSystem.ReadInwardGradeRise(profiles, edge, start, end, out float rise),
                    "The approved inward slope has no recorded heights.");
                float margin = math.min(3f, (end - start) * .12f);
                float run = rise * ratio;
                LandfillInwardCorner first = default, last = default;
                if (m_CornerTrial)
                {
                    float2 previous = math.normalizesafe(a - outline[(edge + outline.Length - 1) % outline.Length]);
                    float2 next = math.normalizesafe(outline[(edge + 2) % outline.Length] - b);
                    float2 previousInward = new float2(-previous.y, previous.x) * math.sign(winding);
                    float2 nextInward = new float2(-next.y, next.x) * math.sign(winding);
                    Require(LandfillInwardCorner.TryCreate(along, inward, previousInward, run, out first) &&
                        LandfillInwardCorner.TryCreate(-along, inward, nextInward, run, out last),
                        "The adjoining edges do not define stable corner transitions.");
                    Require(first.Reserve + last.Reserve + 3f < length,
                        "The two corners leave no separately gradeable part of this edge.");
                    float firstFace = LandfillInwardCorner.AlongNeighbor(-previous, inward, run);
                    float lastFace = LandfillInwardCorner.AlongNeighbor(next, inward, run);
                    Require(firstFace < math.distance(a, outline[(edge + outline.Length - 1) % outline.Length]) &&
                        lastFace < math.distance(b, outline[(edge + 2) % outline.Length]),
                        "The transition would extend beyond the adjoining steep edge.");
                    Log($"CORNER_RESERVES edge={edge + 1} firstNode={edge + 1} lastNode={(edge + 1) % outline.Length + 1} firstM={first.Reserve:F3} lastM={last.Reserve:F3} firstFaceM={firstFace:F3} lastFaceM={lastFace:F3}");
                }
                else
                {
                    start += margin;
                    end -= margin;
                }
                Require(run <= LandfillPreparationSystem.MaxGradeRun && end - start >= (tiled ? 3f : 8f),
                    "The surveyed run or subsection falls outside the physical preview limits.");
                float2 startWorld = a + along * start, endWorld = a + along * end;
                var bounds = new[] { startWorld, endWorld, startWorld + inward * run, endWorld + inward * run };
                float2 min = bounds.Aggregate((x, y) => math.min(x, y));
                float2 max = bounds.Aggregate((x, y) => math.max(x, y));
                int2 lo = PhysicalPixel(ref terrain, min) - 1;
                int2 hi = PhysicalPixel(ref terrain, max) + 1;
                Require(tiled || math.all(hi - lo < 24), "An approved grading patch exceeds the bounded terrain write.");
                int cutUnits = 0, gradedSamples = 0;
                var regionUnits = new int[3]; // Start corner, end corner, and edge body.
                float2 nearestCornerCut = new float2(float.PositiveInfinity);
                for (int z = lo.y; z <= hi.y; z += 24)
                for (int x = lo.x; x <= hi.x; x += 24)
                {
                    var tileStart = new int2(x, z);
                    var cut = ReadRatioPatch(ref terrain, tileStart, math.min(tileStart + 23, hi));
                    int beforeTile = cutUnits;
                    for (int i = 0; i < cut.Before.Length; i++)
                    {
                        float2 point = RatioPatchPoint(ref terrain, cut, i);
                        float station = math.dot(point - a, along), inset = math.dot(point - a, inward);
                        if (station <= start || station >= end || inset <= .05f || inset >= run) continue;
                        float taper = m_CornerTrial
                            ? math.min(first.Factor(station, inset), last.Factor(length - station, inset)) * math.saturate((run - inset) / 4f)
                            : LandfillPreparationSystem.InwardCutTaper(station, inset, start, end, run);
                        if (m_CornerTrial && taper <= 0f) continue;
                        Require(AreaUtils.IntersectArea(AtPhysicalPoint(point), .02f, nodes, triangles) &&
                            WaterUtils.SampleDepth(ref water, AtPhysicalPoint(point)) < .05f, "The approved cut reaches outside the dry landfill.");
                        float2 toe = a + station * along - 24f * inward;
                        float target = TerrainUtils.SampleHeight(ref terrain, AtPhysicalPoint(toe)) + inset / ratio;
                        int units = (int)math.round(math.max(0f, cut.ComposedBefore[i] - target) * taper * terrain.scale.y);
                        Require(units <= cut.Before[i], "The requested cut is below the native height range.");
                        cut.After[i] = (ushort)(cut.Before[i] - units);
                        cutUnits = checked(cutUnits + units);
                        if (units > 0 && (tiled || taper > .999f)) gradedSamples++;
                        if (m_CornerTrial && units > 0)
                        {
                            int region = station < first.Reserve ? 0 : length - station < last.Reserve ? 1 : 2;
                            regionUnits[region] = checked(regionUnits[region] + units);
                            int2 pixel = RatioPixel(cut, i);
                            m_CornerCutRegions.Add(pixel, region);
                            if (region < 2)
                            {
                                float distance = region == 0 ? first.DistanceToBoundary(station, inset) : last.DistanceToBoundary(length - station, inset);
                                nearestCornerCut[region] = math.min(nearestCornerCut[region], distance);
                                if (distance <= 1f / math.min(terrain.scale.x, terrain.scale.z))
                                    m_CornerFaceSamples.Add(pixel, (region, inset, distance));
                            }
                        }
                    }
                    if (cutUnits > beforeTile) patches.Add(cut);
                }
                Require(cutUnits > 0 && gradedSamples > 0, $"Subsection {sectionIndex + 1} produced no measurable cut.");
                if (m_CornerTrial)
                {
                    float cellWidth = 1f / math.min(terrain.scale.x, terrain.scale.z);
                    Log($"CORNER_NEAREST_CUT firstM={nearestCornerCut.x:F3} lastM={nearestCornerCut.y:F3} cellM={cellWidth:F3}");
                    Require(math.all(nearestCornerCut <= cellWidth),
                        $"Edge {edge + 1} cannot demonstrate both face tie-ins. Its closest cut is {nearestCornerCut.x:F2} m at the first end and {nearestCornerCut.y:F2} m at the last end, with a {cellWidth:F2} m sample spacing.");
                }
                m_RatioCutUnits = checked(m_RatioCutUnits + cutUnits);
                var receivers = new List<(LandfillGradingMound Mound, RatioPatch Patch, double[] Weights)>();
                for (int moundIndex = 0; moundIndex < section.Mounds.Length; moundIndex++)
                {
                    var mound = new LandfillGradingMound { Edge = edge, Millimetres = section.Mounds[moundIndex] };
                    if (protectCorners) Require(math.distance(a, mound.Center) >= mound.Radius +
                        (m_CornerTrial ? first.Reserve : LandfillGradingSubsection.CornerSetback) &&
                        math.distance(b, mound.Center) >= mound.Radius +
                        (m_CornerTrial ? last.Reserve : LandfillGradingSubsection.CornerSetback),
                        "A receiving mound reaches a reserved corner.");
                    Require(LandfillGradingFootprints.MoundFits(outline, mound.Center, mound.Radius),
                        "A saved mound no longer fits inside the landfill with its required setback.");
                    var patch = ReadRatioPatch(ref terrain, mound.Center - mound.Radius, mound.Center + mound.Radius);
                    var weights = new double[patch.Before.Length];
                    for (int i = 0; i < weights.Length; i++)
                    {
                        float2 point = RatioPatchPoint(ref terrain, patch, i);
                        weights[i] = math.max(0f, 1f - math.distance(mound.Center, point) / mound.Radius);
                        if (weights[i] == 0) continue;
                        Require(AreaUtils.IntersectArea(AtPhysicalPoint(point), .02f, nodes, triangles) &&
                            WaterUtils.SampleDepth(ref water, AtPhysicalPoint(point)) < .05f, "A mound touches wet ground or extends outside the landfill.");
                    }
                    receivers.Add((mound, patch, weights));
                }
                int[] allocations = m_CornerTrial ? AllocateCornerWaste(receivers, regionUnits, terrain.scale) :
                    Enumerable.Range(0, receivers.Count).Select(i => cutUnits / receivers.Count + (i < cutUnits % receivers.Count ? 1 : 0)).ToArray();
                for (int i = 0; i < receivers.Count; i++)
                {
                    var (mound, patch, weights) = receivers[i];
                    DistributeRatioMound(patch, weights, allocations[i], mound.Radius, terrain.scale.y);
                    patches.Add(patch);
                    mounds.Add(mound);
                    Log($"RATIO_MOUND subsection={sectionIndex + 1} index={i + 1} center={mound.Center} radius={mound.Radius:F3} volume={allocations[i] / (terrain.scale.x * terrain.scale.y * terrain.scale.z):F3}");
                }
                Log($"RATIO_PLAN edge={edge + 1} subsection={sectionIndex + 1} start={start:F3} end={end:F3} ratio=1:{ratio} run={run:F3} cutM3={cutUnits / (terrain.scale.x * terrain.scale.y * terrain.scale.z):F3} moundCount={section.Mounds.Length} gradeSamples={gradedSamples}");
            }

            ComposeRatioPatches(patches, ref terrain, tiled);
            m_RatioPatches = patches.ToArray();
            m_RatioMounds = mounds.ToArray();
            m_TimedSections = Array.Empty<LandfillTimedSection>();
            Log($"RATIO_SECTIONS_READY edge={edge + 1} subsections={sections.Count} cutUnits={m_RatioCutUnits} patches={patches.Count} lotStorage={m_RatioPlannedLotStorage} mainThreadMs={elapsed.Elapsed.TotalMilliseconds:F1}");
            if (m_TimedRatioQuote)
            {
                ExportRatioQuote();
                return;
            }
            File.WriteAllLines(Output("protected-timed.txt"), ReadTimedProtected());
            RecordTimedGaps(outline, verify: false);
            CommitTimedStage(TimedPreparationStage.Surveyed);
            ResumeTimedClock();
        }

        private RatioPatch ReadRatioPatch(ref TerrainHeightData terrain, float2 min, float2 max)
        {
            int2 lo = PhysicalPixel(ref terrain, min) - 1;
            int2 hi = PhysicalPixel(ref terrain, max) + 1;
            return ReadRatioPatch(ref terrain, lo, hi);
        }

        private RatioPatch ReadRatioPatch(ref TerrainHeightData terrain, int2 lo, int2 hi)
        {
            Require(math.all(lo >= 1) && math.all(hi < terrain.resolution.xz - 1) && math.all(hi - lo < 24),
                "An approved grading patch exceeds the bounded terrain write.");
            var patch = new RatioPatch { Min = lo, Size = hi - lo + 1 };
            SelectRatioPatch(patch);
            patch.Before = ReadPhysicalRaw();
            patch.After = (ushort[])patch.Before.Clone();
            patch.ComposedBefore = ReadPhysicalHeights(ref terrain);
            return patch;
        }

        private static int2 RatioPixel(RatioPatch patch, int i) => patch.Min + new int2(i % patch.Size.x, i / patch.Size.x);
        private static float2 RatioPatchPoint(ref TerrainHeightData terrain, RatioPatch patch, int index) =>
            PhysicalWorld(ref terrain, RatioPixel(patch, index));

        private void SelectRatioPatch(RatioPatch patch)
        {
            m_PhysicalRecord.PatchMin = patch.Min;
            m_PhysicalRecord.PatchSize = patch.Size;
        }

        private void ComposeRatioPatches(List<RatioPatch> patches, ref TerrainHeightData terrain, bool divided)
        {
            var changes = new Dictionary<int2, int>();
            var overlapping = new HashSet<int2>();
            foreach (var patch in patches)
                for (int i = 0; i < patch.Before.Length; i++)
                {
                    int delta = patch.After[i] - patch.Before[i];
                    if (delta == 0) continue;
                    int2 pixel = RatioPixel(patch, i);
                    if (changes.TryGetValue(pixel, out int previous))
                    {
                        Require(divided && previous > 0 && delta > 0, "Two approved earthwork footprints overlap a cut.");
                        overlapping.Add(pixel);
                    }
                    changes[pixel] = previous + delta;
                }
            if (overlapping.Count > 0)
            {
                var checkedHill = new HashSet<int2>();
                var neighbors = new[] { new int2(1, 0), new int2(-1, 0), new int2(0, 1), new int2(0, -1) };
                foreach (int2 overlap in overlapping)
                {
                    if (!checkedHill.Add(overlap)) continue;
                    var pending = new List<int2> { overlap };
                    for (int index = 0; index < pending.Count; index++)
                    {
                        int2 pixel = pending[index];
                        float height = changes[pixel] / terrain.scale.y;
                        Require(height <= 64.015f, "The combined receiving hill exceeds the 64 m design range.");
                        foreach (int2 step in neighbors)
                        {
                            int2 adjacent = pixel + step;
                            changes.TryGetValue(adjacent, out int units);
                            float adjacentRise = math.max(0, units) / terrain.scale.y;
                            float distance = step.x == 0 ? 1f / terrain.scale.z : 1f / terrain.scale.x;
                            Require(math.abs(height - adjacentRise) <= distance / 4f + .015f,
                                "The combined receiving hill is steeper than 1:4. Choose another receiving area.");
                            if (units > 0 && checkedHill.Add(adjacent)) pending.Add(adjacent);
                        }
                    }
                }
                Log($"RATIO_COMBINED_HILLS mergedSamples={overlapping.Count} checkedSamples={checkedHill.Count}");
            }
            // Shared patch pixels all carry the same final grade, including each approved addition.
            foreach (var patch in patches)
                for (int i = 0; i < patch.Before.Length; i++)
                    if (changes.TryGetValue(RatioPixel(patch, i), out int delta))
                    {
                        int height = patch.Before[i] + delta;
                        Require(height >= 0 && height <= ushort.MaxValue, "The combined grade exceeds the native height range.");
                        patch.After[i] = (ushort)height;
                    }
        }

        private static void DistributeRatioMound(RatioPatch patch, double[] weights, int share, float radius, float scale)
        {
            double total = weights.Sum();
            Require(total > 0d && share > 0 && share / total / scale <= (radius / 4f) + .015f,
                $"The measured cut exceeds the saved mound's capacity. Needed {share / Math.Max(total, .0001) / scale:F2} m of rise.");
            int used = 0;
            double fraction = 0d;
            for (int i = 0; i < weights.Length; i++)
            {
                if (weights[i] == 0d) continue;
                // Cumulative rounding distributes one conserved integer volume across the native heightmap.
                fraction += share * weights[i] / total;
                int target = (int)Math.Round(fraction);
                int height = patch.Before[i] + target - used;
                Require(height <= ushort.MaxValue, "A saved mound exceeds the native height range.");
                patch.After[i] = (ushort)height;
                used = target;
            }
            Require(used == share, "Mound placement did not conserve the encoded cut.");
        }

        private int[] AllocateCornerWaste(List<(LandfillGradingMound Mound, RatioPatch Patch, double[] Weights)> receivers,
            int[] regionUnits, float3 scale, string[] sources = null)
        {
            if (sources == null)
            {
                Require(regionUnits.All(units => units > 0), "The selected test edge must produce a measurable cut in both corners and the edge body.");
                sources = new[] { "First corner", "Last corner", "Edge body" };
            }
            int[] capacity = receivers.Select(receiver => (int)Math.Floor(receiver.Weights.Sum() * scale.y *
                ((receiver.Mound.Radius / 4f) + .015f))).ToArray();
            var fill = new int[receivers.Count];
            var ledger = new List<string> { "source,cutUnits,cutM3,receiverUnits" };
            for (int region = 0; region < regionUnits.Length; region++)
            {
                int remaining = regionUnits[region];
                if (remaining == 0) continue;
                Require(capacity.Sum() >= remaining, $"{sources[region]} has no fitted waste destination after the earlier allocations.");
                var assigned = new int[capacity.Length];
                for (int i = 0; i < capacity.Length; i++)
                {
                    int target = (regionUnits[region] + capacity.Length - 1) / capacity.Length;
                    assigned[i] = math.min(remaining, math.min(target, capacity[i]));
                    remaining -= assigned[i];
                }
                for (int i = 0; i < capacity.Length && remaining > 0; i++)
                {
                    int extra = math.min(remaining, capacity[i] - assigned[i]);
                    assigned[i] += extra;
                    remaining -= extra;
                }
                Require(remaining == 0, $"{sources[region]} could not be allocated to the approved mounds.");
                for (int i = 0; i < capacity.Length; i++)
                {
                    capacity[i] -= assigned[i];
                    fill[i] += assigned[i];
                }
                float cubicMetres = regionUnits[region] / (scale.x * scale.y * scale.z);
                ledger.Add(FormattableString.Invariant($"{sources[region]},{regionUnits[region]},{cubicMetres:F3},\"{string.Join(",", assigned)}\""));
                Log($"CORNER_WASTE_RESERVED source={sources[region]} units={regionUnits[region]} m3={cubicMetres:F3} remainingCapacityUnits={capacity.Sum()}");
            }
            File.WriteAllLines(Output("corner-waste-ledger.csv"), ledger);
            return fill;
        }

        private void AdvanceTimedRatioWork(TimedPreparationStage stage)
        {
            if (m_PerimeterCornerTrial && m_RatioRollingBack)
            {
                CheckRatioRollback();
                return;
            }
            if (RecordSecondSiteProtectionDifference($"grade-{stage}"))
            {
                const string cause = "The native landfill outline, access lanes or fences changed during inward grading.";
                if (m_PerimeterCornerTrial && stage == TimedPreparationStage.Graded)
                {
                    m_PerimeterProtectionRecovery = true;
                    string correctionConflict = TestPerimeterCurveCorrector() ? CheckPerimeterGroundCorrection() : "";
                    StartRatioRollback(new InvalidOperationException(correctionConflict.Length > 0 ? correctionConflict : cause));
                    return;
                }
                Require(false, cause);
            }
            if (stage == TimedPreparationStage.Surveyed)
            {
                VerifyRatioPatches(graded: false);
                if (m_ApprovedCornerFinish)
                {
                    StartCornerFinish(EntityManager.GetBuffer<LandfillCornerFinish>(m_Facility, true)[0], commit: true);
                    return;
                }
            }
            if (m_ApprovedCornerFinish && stage == TimedPreparationStage.Open)
            {
                ReplaceUntouchedTimedStock();
                AdvanceMultiEdgeStage(TimedPreparationStage.StockReplaced);
                return;
            }
            if (m_ApprovedCornerFinish && stage == TimedPreparationStage.StockReplaced)
            {
                if (m_PreviewCorner.Surface.Length == 0) AdvanceMultiEdgeStage(TimedPreparationStage.Surfaces);
                else StartCornerSurfaceTool();
                return;
            }
            if (m_ApprovedCornerFinish && stage == TimedPreparationStage.Surfaces)
            {
                CompleteCornerPlacement();
                return;
            }
            if (stage == TimedPreparationStage.Surveyed || m_ApprovedCornerFinish && stage == TimedPreparationStage.Fenced)
            {
                VerifyRatioPatches(graded: false);
                m_ApprovedCornerGradeWritten = m_ApprovedCornerFinish;
                WriteRatioPatches(graded: true);
                m_GradeCompositionDeadline = DateTime.UtcNow.AddSeconds(12);
                AdvanceMultiEdgeStage(TimedPreparationStage.Graded);
                return;
            }
            Require(stage == TimedPreparationStage.Graded, "Unexpected inward preparation stage.");
            if (m_RatioRollingBack)
            {
                CheckRatioRollback();
                return;
            }
            if (!m_RatioCheckedLotStorage)
            {
                m_RatioCheckedLotStorage = true;
                int current = EntityManager.GetComponentData<Storage>(m_WasteArea).m_Amount;
                Log($"RATIO_COMPOSITION_STORAGE surveyed={m_RatioPlannedLotStorage} current={current}");
                if (m_TimedRatioFixture && current < m_RatioPlannedLotStorage)
                {
                    // Compare the terrain at the same actual storage amount that produced the approved surface.
                    Require(m_Simulation.selectedSpeed == 0f, "Pause the disposable site before restoring its comparison fill.");
                    FillDisposableStorage(m_WasteArea, m_RatioPlannedLotStorage - current);
                    World.GetExistingSystemManaged<LandfillClosureSystem>().RefreshFilledLotTerrain(m_WasteArea);
                    m_GradeCompositionDeadline = DateTime.UtcNow.AddSeconds(12);
                    m_CheckFrame = UnityEngine.Time.frameCount + 10;
                    return;
                }
            }
            try
            {
                if (!VerifyRatioPatches(graded: true, mayWaitForComposition: (m_RatioSecondSite || m_SingleMoundTrial) &&
                    DateTime.UtcNow < m_GradeCompositionDeadline))
                {
                    m_CheckFrame = UnityEngine.Time.frameCount + 10;
                    return;
                }
            }
            catch (RatioCompositionException error) when ((m_RatioSecondSite || m_SingleMoundTrial) && m_TimedRatioFixture)
            {
                if (m_RatioRetried && m_RatioAdjustments < 2 && TryAdjustRatioMounds(error.Differences))
                {
                    m_RatioAdjustments++;
                    WriteRatioPatches(graded: true);
                    m_GradeCompositionDeadline = DateTime.UtcNow.AddSeconds(12);
                    m_CheckFrame = UTime.frameCount + 10;
                    TimedButtonStatus = "Rechecking the visible mound heights after a bounded local correction.";
                    return;
                }
                // The raw write was verified before the visible terrain check failed.
                StartRatioRollback(error);
                return;
            }
            if (m_SingleMoundTrial)
            {
                Require(!RecordSecondSiteProtectionDifference("single-mound-grade"),
                    "Grading changed the storage outline, fences, or access lanes.");
                RecordTimedGaps(EntityManager.GetBuffer<LandfillPreparationOutline>(m_Facility, true)
                    .AsNativeArray().ToArray().Select(node => node.Position.xz).ToArray(), verify: true);
                VerifyPerimeterGroundGrid("before-save");
                VerifyMixedGround("before-save");
                WriteRatioTerrainComparison(observed: true);
                if (m_ApprovedCornerFinish)
                    FinishApprovedCornerGrade();
                else SaveCopy();
                return;
            }
            var closure = World.GetExistingSystemManaged<LandfillClosureSystem>();
            Require(closure.TryReadStorage(m_Facility, out long waste, out long capacity), "The graded facility has no readable storage.");
            if (waste < capacity && m_TimedRatioFixture)
            {
                Log($"RATIO_CAP_FIXTURE refilled={capacity - waste}");
                FillTimedStorageAndRefresh(capacity - waste, TimedRefreshTarget.Cover);
                return;
            }
            StartRefreshedRatioCover();
        }

        private void StartRatioRollback(InvalidOperationException error)
        {
            m_RatioGradeFailure = error;
            m_RatioRollingBack = true;
            WriteRatioPatches(graded: false);
            m_GradeCompositionDeadline = DateTime.UtcNow.AddSeconds(12);
            m_CheckFrame = UTime.frameCount + 10;
            TimedButtonStatus = "Restoring the original ground before rechecking the approved grade.";
            Log($"RATIO_TERRAIN_ROLLBACK retryUsed={m_RatioRetried} reason={error.Message}");
        }

        private void WriteRatioPatches(bool graded)
        {
            foreach (var patch in m_RatioPatches)
            {
                SelectRatioPatch(patch);
                WritePhysicalTerrain(graded ? patch.After : patch.Before);
            }
        }

        private bool TryAdjustRatioMounds(Dictionary<int2, (float Planned, float Observed)> differences)
        {
            if (differences == null || differences.Count == 0) return false;
            var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
            const float maxCorrectionMetres = .75f;
            int maxCorrectionUnits = (int)math.round(maxCorrectionMetres * terrain.scale.y);
            bool trim = m_RatioAdjustments == 1;
            var existing = new Dictionary<int2, int>();
            if (trim)
                foreach (var patch in m_RatioPatches)
                    for (int i = 0; i < patch.After.Length; i++)
                        if (patch.After[i] != patch.PlannedAfter[i])
                            existing[RatioPixel(patch, i)] = patch.After[i] - patch.PlannedAfter[i];
            var corrections = new Dictionary<int2, int>();
            foreach (var sample in differences)
            {
                var (planned, observed) = sample.Value;
                float visibleGain = observed / planned;
                int appliedUnits = 0;
                if (trim)
                {
                    if (!existing.TryGetValue(sample.Key, out appliedUnits) ||
                        !m_RatioBeforeAdjustment.TryGetValue(sample.Key, out var previous))
                        return false;
                    visibleGain = (observed - previous.Observed) * terrain.scale.y / appliedUnits;
                }
                else if (observed >= planned && !m_CornerTrial) return false;
                if (visibleGain < .25f) return false;
                float missing = planned - observed;
                int units = (int)math.round(missing * terrain.scale.y / visibleGain);
                if (units == 0) units = Math.Sign(missing);
                int minimum = m_CornerTrial ? -maxCorrectionUnits : 0;
                if (appliedUnits + units < minimum || appliedUnits + units > maxCorrectionUnits) return false;
                corrections.Add(sample.Key, units);
            }
            // Leave the planned visible surface and conserved volume independent of the base raster adjustment.
            foreach (var patch in m_RatioPatches)
                for (int i = 0; i < patch.Before.Length; i++)
                    if (corrections.TryGetValue(RatioPixel(patch, i), out int delta) &&
                        (patch.After[i] <= patch.Before[i] || patch.After[i] + delta > ushort.MaxValue ||
                            patch.After[i] + delta <= patch.Before[i]))
                        return false;
            if (!trim) m_RatioBeforeAdjustment = differences;
            foreach (var patch in m_RatioPatches)
            {
                patch.PlannedAfter ??= (ushort[])patch.After.Clone();
                for (int i = 0; i < patch.Before.Length; i++)
                    if (corrections.TryGetValue(RatioPixel(patch, i), out int delta))
                        patch.After[i] = (ushort)(patch.After[i] + delta);
            }
            Log($"RATIO_COMPOSITION_CORRECTION pass={m_RatioAdjustments + 1} samples={corrections.Count} maxRawChangeM={corrections.Values.Max(units => Math.Abs(units)) / terrain.scale.y:F3}");
            return true;
        }

        private void CheckRatioRollback()
        {
            bool canWait = DateTime.UtcNow < m_GradeCompositionDeadline;
            try
            {
                if (!VerifyRatioPatches(graded: false, mayWaitForComposition: canWait))
                {
                    m_CheckFrame = UTime.frameCount + 10;
                    return;
                }
            }
            catch (RatioCompositionException error) when (m_PerimeterCornerTrial)
            {
                PausePerimeterForCorrection(error.Message);
                return;
            }
            if (m_PerimeterProtectionRecovery && RecordSecondSiteProtectionDifference("restored-original-grade"))
            {
                if (canWait) m_CheckFrame = UTime.frameCount + 10;
                else PausePerimeterForCorrection("The original fence or access alignment could not be verified after restoring the ground.");
                return;
            }
            Log($"RATIO_TERRAIN_ROLLBACK_VERIFIED patches={m_RatioPatches.Length}");
            if (m_PerimeterProtectionRecovery && m_PerimeterGroundCorrectionBlocked)
            {
                PausePerimeterForCorrection(m_RatioGradeFailure.Message);
                return;
            }
            if (m_RatioRetried)
            {
                if (!m_PerimeterCornerTrial) throw m_RatioGradeFailure;
                PausePerimeterForCorrection(m_RatioGradeFailure.Message);
                return;
            }
            m_RatioRollingBack = false;
            m_RatioRetried = true;
            WriteRatioPatches(graded: true);
            m_GradeCompositionDeadline = DateTime.UtcNow.AddSeconds(12);
            m_CheckFrame = UTime.frameCount + 10;
            TimedButtonStatus = "Ground restored and verified. Retrying the approved grade once.";
        }

        private void PausePerimeterForCorrection(string reason)
        {
            RestoreOpenedCornerFence();
            if (EntityManager.HasComponent<LandfillTimedPreparation>(m_Facility))
                EntityManager.RemoveComponent<LandfillTimedPreparation>(m_Facility);
            m_RatioRollingBack = false;
            m_Step = Step.TimedButtonWaiting;
            TimedButtonStatus = $"Engineers paused at a repeatable grading discrepancy. {reason} Review the affected area before retrying.";
            World.GetExistingSystemManaged<LandfillLifecycleUISystem>()?.ReportTimedPreparationFailure(m_Facility, TimedButtonStatus);
            Log($"PERIMETER_CORRECTION_REQUIRED {reason}");
            ShowPreparation();
            if (TestPerimeterCurveCorrector()) Finish("PERIMETER_CURVE_CORRECTION_BLOCKED");
        }

        private void StartRefreshedRatioCover()
        {
            Require(m_Preparation.TryRead(m_Facility, out var project), "The graded facility has no recorded project.");
            VerifyRatioPatches(graded: true);
            project.Phase = PreparationPhase.Ready;
            project.Design = PreparationDesign.KeepGrade;
            project.QuotedRevision = 0;
            EntityManager.SetComponentData(m_Facility, project);
            var surface = World.GetExistingSystemManaged<LandfillSurfacePrototype>();
            if (m_TimedRatioFixture && !m_RatioSecondSite && !surface.TileOverrideEnabled(m_Facility))
                surface.ToggleTileOverride(m_Facility);
            bool accelerate = m_TimedRatioFixture && !m_TimedRatioReplay;
            surface.StartTimedRatioCover(m_Facility, accelerate);
            Require(surface.HasCappingPlan(m_Facility), surface.CappingStatus(m_Facility));
            m_LastRatioCover = Entity.Null;
            m_Deadline = DateTime.UtcNow.AddMinutes(accelerate ? 5 : 12);
            m_Simulation.selectedSpeed = 3f;
            m_Step = Step.TimedRatioCover;
            TimedButtonStatus = "The approved inward grade and mounds are built. The cover sequence has started.";
            Log($"RATIO_CAP_STARTED mounds={m_RatioMounds.Length} stageTimersAccelerated={accelerate}");
        }

        private string ResumeVerifiedRatioCover(string approved)
        {
            try
            {
                Require(approved == File.ReadAllText(Output("accepted-grading-draft.txt")).Trim(),
                    "The saved plan differs from the grade already built. Use the built design to restart cover.");
                Require(!RecordSecondSiteProtectionDifference("restart"),
                    "The storage outline, fence, or access changed since grading.");
                StartRefreshedRatioCover();
                Log($"RATIO_REUSED_VERIFIED_GRADE facility={m_Facility}");
                return "";
            }
            catch (InvalidOperationException error)
            {
                return error.Message;
            }
        }

        private bool VerifyRatioPatches(bool graded, bool mayWaitForComposition = false)
        {
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            float heightTolerance = graded && m_CornerTrial ? CornerDesignHeightTolerance : .03f;
            var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
            var actualChanges = new Dictionary<int2, float>();
            var errors = new List<string>();
            var differences = new Dictionary<int2, (float Planned, float Observed)>();
            bool correctionPossible = graded;
            float largestError = 0f, largestExpected = 0f, largestObserved = 0f;
            int2 largestPixel = default;
            int worstPatch = 0;
            for (int patchIndex = 0; patchIndex < m_RatioPatches.Length; patchIndex++)
            {
                var patch = m_RatioPatches[patchIndex];
                SelectRatioPatch(patch);
                Require(ReadPhysicalRaw().SequenceEqual(graded ? patch.After : patch.Before),
                    "The native terrain changed outside the approved sequence.");
                float[] heights = ReadPhysicalHeights(ref terrain);
                ushort[] planned = patch.PlannedAfter ?? patch.After;
                for (int i = 0; i < heights.Length; i++)
                {
                    float expected = graded ? (planned[i] - patch.Before[i]) / terrain.scale.y : 0f;
                    float delta = heights[i] - patch.ComposedBefore[i];
                    float error = math.abs(delta - expected);
                    if (error >= heightTolerance && !mayWaitForComposition)
                    {
                        int2 pixel = RatioPixel(patch, i);
                        errors.Add(FormattableString.Invariant(
                            $"{patchIndex + 1},{pixel.x},{pixel.y},{patch.Before[i]},{patch.After[i]},{expected:F5},{delta:F5}"));
                        if (expected > 0f && delta >= 0f)
                            differences[pixel] = (expected, delta);
                        else correctionPossible = false;
                    }
                    if (error > largestError)
                    {
                        largestError = error;
                        largestExpected = expected;
                        largestObserved = delta;
                        largestPixel = RatioPixel(patch, i);
                        worstPatch = patchIndex;
                    }
                    if (expected != 0f) actualChanges[RatioPixel(patch, i)] = delta;
                }
            }
            if (largestError >= heightTolerance)
            {
                if (mayWaitForComposition) return false;
                string name = m_RatioRollingBack ? "composed-terrain-rollback-discrepancies.csv" :
                    m_RatioAdjustments == 2 ? "composed-terrain-trim-discrepancies.csv" :
                    m_RatioAdjustments == 1 ? "composed-terrain-correction-discrepancies.csv" :
                    m_RatioRetried ? "composed-terrain-retry-discrepancies.csv" : "composed-terrain-discrepancies.csv";
                File.WriteAllLines(Output(name),
                    new[] { "patch,pixelX,pixelZ,rawBefore,rawAfter,plannedDeltaM,observedDeltaM" }.Concat(errors));
                throw new RatioCompositionException(FormattableString.Invariant(
                    $"The composed terrain differed at patch {worstPatch + 1}, pixel {largestPixel}. Expected {largestExpected:F3} m, observed {largestObserved:F3} m."),
                    correctionPossible ? differences : null);
            }
            if (!graded) return true;
            double cellArea = 1d / (terrain.scale.x * terrain.scale.z);
            double cut = actualChanges.Values.Sum(delta => Math.Max(-delta, 0d)) * cellArea;
            double fill = actualChanges.Values.Sum(delta => Math.Max(delta, 0d)) * cellArea;
            if (FullCornerCapacity)
            {
                double quote = EntityManager.GetBuffer<LandfillGradingTopsoil>(m_Facility, true)
                    .AsNativeArray().ToArray().Sum(line => line.Volume);
                Require(cut < .01 && Math.Abs(fill - quote) < 1d,
                    FormattableString.Invariant($"Imported fill differs from the approved grade. Cut {cut:F3}, fill {fill:F3}, quote {quote:F3} m³."));
                Log($"FULL_CORNER_IMPORT_MEASURED cutM3={cut:F3} fillM3={fill:F3} quoteM3={quote:F3} maxGradeDeltaM={largestError:F5}");
                return true;
            }
            if (TestsCorner4Outward && cut > 0 && Math.Abs(cut - fill) >= 1d)
            {
                if (mayWaitForComposition) return false;
                if (m_RatioAdjustments < 2 && TryBalanceCorner4Donor(ref terrain, cut, fill, cellArea))
                {
                    m_RatioAdjustments++;
                    WriteRatioPatches(graded: true);
                    m_GradeCompositionDeadline = DateTime.UtcNow.AddSeconds(12);
                    return false;
                }
            }
            Require(cut > 0 && Math.Abs(cut - fill) < 1d, FormattableString.Invariant(
                $"The composed cut and fill do not balance. Cut {cut:F3} m³, fill {fill:F3} m³."));
            if (m_PerimeterCornerTrial)
            {
                var measured = new double[m_PerimeterWasteSources.Length];
                foreach (var pixel in m_CornerCutRegions)
                    measured[pixel.Value] += Math.Max(0, -actualChanges[pixel.Key]) * cellArea;
                Require(Math.Abs(measured.Sum() - cut) < .01 && measured.All(amount => amount > 0),
                    "The visible perimeter grade is missing a measurable corner or edge cut.");
                File.WriteAllLines(Output("perimeter-waste-readback.csv"),
                    new[] { "source,measuredCutM3" }.Concat(measured.Select((value, index) =>
                        FormattableString.Invariant($"{m_PerimeterWasteSources[index]},{value:F3}"))));
                if (IsInteriorDonorTrial)
                    Log($"INTERIOR_DONOR_MEASURED cutM3={cut:F3} shoulderFillM3={fill:F3}");
                else
                    Log($"PERIMETER_WASTE_MEASURED cornerWasteM3={measured.Take(measured.Length / 2).Sum():F3} cutM3={cut:F3} moundFillM3={fill:F3}");
                Log($"CORNER_DESIGN_HEIGHT_CHECK maxOriginalDesignDeltaM={largestError:F5} verticalToleranceM={heightTolerance:F2}");
            }
            else if (m_AdjacentCornerTrial)
            {
                var measured = new double[AdjacentWasteSources.Length];
                foreach (var pixel in m_CornerCutRegions)
                    measured[pixel.Value] += Math.Max(0, -actualChanges[pixel.Key]) * cellArea;
                Require(Math.Abs(measured.Sum() - cut) < .01 && measured[0] > 0 && measured[3] > 0 && measured[4] > 0,
                    "The visible shared corner and both edge grades do not reconcile.");
                File.WriteAllLines(Output("adjacent-waste-readback.csv"),
                    new[] { "source,measuredCutM3" }.Concat(measured.Select((value, index) =>
                        FormattableString.Invariant($"{AdjacentWasteSources[index]},{value:F3}"))));
                Log($"ADJACENT_CORNER_MEASURED sharedM3={measured[0]:F3} firstBodyM3={measured[3]:F3} secondBodyM3={measured[4]:F3} moundFillM3={fill:F3}");
                Log($"CORNER_DESIGN_HEIGHT_CHECK maxOriginalDesignDeltaM={largestError:F5} verticalToleranceM={heightTolerance:F2}");
            }
            else if (m_CornerTrial)
            {
                Log($"CORNER_DESIGN_HEIGHT_CHECK maxOriginalDesignDeltaM={largestError:F5} verticalToleranceM={heightTolerance:F2}");
                var measured = new double[3];
                foreach (var pixel in m_CornerCutRegions)
                    measured[pixel.Value] += Math.Max(0, -actualChanges[pixel.Key]) * cellArea;
                Require(Math.Abs(measured.Sum() - cut) < .01, "The visible corner and edge cuts do not reconcile.");
                Log($"CORNER_WASTE_MEASURED firstM3={measured[0]:F3} lastM3={measured[1]:F3} edgeM3={measured[2]:F3} moundFillM3={fill:F3}");
                var face = new List<string> { "corner,pixelX,pixelZ,insetM,boundaryDistanceM,observedCutM" };
                var faceCount = new int[2];
                foreach (var sample in m_CornerFaceSamples)
                {
                    var (region, inset, distance) = sample.Value;
                    float depth = -actualChanges[sample.Key];
                    if (depth > .03f) faceCount[region]++;
                    face.Add(FormattableString.Invariant($"{region + 1},{sample.Key.x},{sample.Key.y},{inset:F3},{distance:F3},{depth:F5}"));
                }
                File.WriteAllLines(Output("corner-face-readback.csv"), face);
                Require(faceCount.All(count => count > 0), "The built grade differs from the planned cells beside an adjoining face.");
                Log($"CORNER_NEAR_BOUNDARY_VERIFIED firstSamples={faceCount[0]} lastSamples={faceCount[1]}");
            }
            Log($"RATIO_TERRAIN_VERIFIED cutM3={cut:F3} moundFillM3={fill:F3} encodedCut={m_RatioCutUnits} patches={m_RatioPatches.Length} mainThreadMs={elapsed.Elapsed.TotalMilliseconds:F1}");
            return true;
        }

        private int m_RatioCancellationFrame;
        private uint m_RatioCancellationSimulationFrame;

        private void VerifyTimedRatioCover()
        {
            var surface = World.GetExistingSystemManaged<LandfillSurfacePrototype>();
            var closure = World.GetExistingSystemManaged<LandfillClosureSystem>();
            Require(DateTime.UtcNow < m_Deadline, $"The native cover sequence timed out. {surface.CappingStatus(m_Facility)}");
            if (m_TimedRatioFixture && !m_RatioSecondSite) surface.ConfirmKnownSouthMountainCapConflicts(m_Facility);
            if (!EntityManager.HasComponent<LandfillCappingPlan>(m_Facility))
            {
                m_RatioCancellationFrame = UnityEngine.Time.frameCount;
                m_RatioCancellationSimulationFrame = m_Simulation.frameIndex;
                m_Deadline = DateTime.UtcNow.AddSeconds(12);
                TimedButtonStatus = "Capping cancelled. The verified grade is still in place. Begin Pre-capping to restart cover.";
                m_Step = Step.RatioCancellationReview;
                Log($"RATIO_CANCELLATION_RECEIVED previousCover={m_LastRatioCover} status={surface.CappingStatus(m_Facility)}");
                return;
            }
            var cap = EntityManager.GetComponentData<LandfillCappingPlan>(m_Facility);
            if (cap.Cover != Entity.Null && cap.Cover != m_LastRatioCover)
            {
                m_LastRatioCover = cap.Cover;
                Log($"RATIO_CAP_COVER entity={cap.Cover} {surface.CappingStatus(m_Facility)}");
                if (m_RatioSecondSite) RecordSecondSiteProtectionDifference($"cover-{cap.Cover.Index}");
            }
            if (closure.GetPhase(m_Facility) != LandfillLifecyclePhase.Closed) return;
            m_Simulation.selectedSpeed = 0f;
            Require(surface.VerifyTimedRatioCover(m_Facility, m_WasteArea, m_RatioMounds),
                "The final native cap does not cover the approved mound footprints.");
            Require(!RecordSecondSiteProtectionDifference("closed"),
                "The cap changed the original storage outline, fences, or access lanes.");
            VerifyRatioPatches(graded: true);
            WriteRatioTerrainComparison(observed: true);
            RecordTimedGaps(EntityManager.GetBuffer<LandfillPreparationOutline>(m_Facility, true)
                .AsNativeArray().ToArray().Select(node => node.Position.xz).ToArray(), verify: true);
            Log($"RATIO_CAP_VERIFIED finalGrass=True mounds={m_RatioMounds.Length} storageOutlineExact=True accessGapExact=True");
            SaveCopy();
        }

        private void VerifyRatioCancellation()
        {
            if (DateTime.UtcNow < m_Deadline) return;
            var closure = World.GetExistingSystemManaged<LandfillClosureSystem>();
            Require(closure.GetPhase(m_Facility) == LandfillLifecyclePhase.Operating &&
                !EntityManager.HasComponent<LandfillCappingPlan>(m_Facility),
                "The cancelled facility did not remain Operating.");
            Require(m_LastRatioCover == Entity.Null || !EntityManager.Exists(m_LastRatioCover) ||
                EntityManager.HasComponent<Game.Common.Deleted>(m_LastRatioCover),
                "The committed cap cover remained after cancellation.");
            int frames = UnityEngine.Time.frameCount - m_RatioCancellationFrame;
            uint simTicks = unchecked(m_Simulation.frameIndex - m_RatioCancellationSimulationFrame);
            Require(frames > 1, "No Unity frame progress after cancellation.");
            Require(!RecordSecondSiteProtectionDifference("cancelled"),
                "Cancellation changed the protected storage outline, fences, or access.");
            Log($"RATIO_CANCELLATION_VERIFIED operating=True hadCover={m_LastRatioCover != Entity.Null} unityFrames={frames} simulationTicks={simTicks}");
            m_Step = Step.RatioCoverRetryWaiting;
        }

        private string m_LastProtectedDifferenceStage;
        private string[] m_LastProtectedDifference;

        private bool RecordSecondSiteProtectionDifference(string stage)
        {
            var expected = File.ReadAllLines(Output("protected-timed.txt"));
            var observed = ReadTimedProtected();
            if (observed.SequenceEqual(expected)) return false;
            if (TestsPlateauFill && TryVerifyPlateauProtection(stage, expected, ref observed)) return false;
            if (m_RatioSecondSite)
            {
                var removed = expected.Except(observed).ToArray();
                var added = observed.Except(expected).ToArray();
                var difference = removed.Select(line => "- " + line).Concat(added.Select(line => "+ " + line)).ToArray();
                bool changed = stage != m_LastProtectedDifferenceStage || !difference.SequenceEqual(m_LastProtectedDifference);
                if (changed)
                {
                    File.WriteAllLines(Output($"protected-difference-{stage}.txt"), difference);
                    m_LastProtectedDifferenceStage = stage;
                    m_LastProtectedDifference = difference;
                }
                if (m_CornerTrial && expected.Length == observed.Length &&
                    TryVerifyCornerCurveHeights(removed, added, out float maxChange))
                {
                    if (changed)
                        Log($"CORNER_CURVE_SETTLING stage={stage} movedCurves={removed.Length} maxVerticalM={maxChange:F4} horizontalExact=True");
                    return false;
                }
                Log($"SECOND_SITE_PROTECTED_DIFFERENCE stage={stage} changedEntries={difference.Length}");
            }
            return true;
        }

        private static bool TryVerifyCornerCurveHeights(string[] before, string[] after, out float maxChange)
        {
            maxChange = 0f;
            if (before.Length == 0 || before.Length != after.Length) return false;
            var original = new Dictionary<string, float[]>(StringComparer.Ordinal);
            foreach (string row in before)
                if (!ReadCornerCurveHeights(row, out string key, out float[] heights) || !original.TryAdd(key, heights))
                    return false;
            foreach (string row in after)
            {
                if (!ReadCornerCurveHeights(row, out string key, out float[] heights) ||
                    !original.Remove(key, out float[] baseline)) return false;
                for (int i = 0; i < heights.Length; i++)
                    maxChange = math.max(maxChange, math.abs(heights[i] - baseline[i]));
                if (maxChange >= CornerDesignHeightTolerance) return false;
            }
            return original.Count == 0;
        }

        private static bool ReadCornerCurveHeights(string row, out string key, out float[] heights)
        {
            key = "";
            heights = new float[4];
            string[] fields = row.Split('|');
            if (fields.Length != 6 && fields.Length != 8) return false;
            string prefab = fields[0].StartsWith("cut=", StringComparison.Ordinal) ? fields[0].Substring(4) : fields[0];
            if (prefab != "FenceIndustrialHigh02" && prefab != "Connection Lane") return false;
            for (int i = 0; i < heights.Length; i++)
            {
                string[] point = fields[i + 2].Split(',');
                if (point.Length != 3 ||
                    !float.TryParse(point[1], NumberStyles.Float, CultureInfo.InvariantCulture, out heights[i]) ||
                    !math.isfinite(heights[i])) return false;
                fields[i + 2] = $"{point[0]},{point[2]}";
            }
            key = string.Join("|", fields);
            return true;
        }
    }
}
#endif
