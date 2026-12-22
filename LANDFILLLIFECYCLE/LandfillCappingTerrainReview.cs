using System;
using System.Collections.Generic;
using Colossal.Serialization.Entities;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine.Rendering;

namespace LANDFILLLIFECYCLE
{
    public struct LandfillCappingGradeGrid : IComponentData, ISerializable
    {
        internal float3 Scale, Offset;
        internal int2 Resolution;

        public void Serialize<T>(T writer) where T : IWriter
        {
            writer.Write(Scale);
            writer.Write(Offset);
            writer.Write(Resolution);
        }

        public void Deserialize<T>(T reader) where T : IReader
        {
            reader.Read(out Scale);
            reader.Read(out Offset);
            reader.Read(out Resolution);
        }
    }

    public partial class LandfillSurfacePrototype
    {
        private const double CappingGradeTolerance = .5;
        private const double CappingTerrainReviewSeconds = 15;

        private sealed class CappingTerrainReview
        {
            internal Entity Site;
            internal bool Resume;
            internal int2 First, Size;
            internal LandfillCappingGradeGrid Grid;
            internal AsyncGPUReadbackRequest Request;
            internal double Deadline;
            internal LandfillOutwardGradeCell[][] Patches;
            internal int Patch;
            internal readonly Dictionary<int2, ushort> Samples = new();
        }

        private CappingTerrainReview m_CappingTerrainReview;
        private readonly Dictionary<Entity, (bool Resume, string Message)> m_CappingTerrainFailures = new();

        internal bool CappingTerrainReviewBlocked(Entity site) => m_CappingTerrainFailures.ContainsKey(site);

        private bool NeedsCappingTerrainReview(Entity site) =>
            EM.HasBuffer<LandfillOutwardGradeCell>(site) && EM.GetBuffer<LandfillOutwardGradeCell>(site, true).Length > 0;

        private LandfillCappingGradeGrid ReadCappingGradeGrid()
        {
            var terrain = m_Terrain.GetHeightData(waitForPending: false);
            Require(terrain.isCreated && math.all(terrain.resolution.xz > 2) && math.all(terrain.scale > 0),
                "The terrain heights are still loading");
            return new LandfillCappingGradeGrid
            {
                Scale = terrain.scale, Offset = terrain.offset, Resolution = terrain.resolution.xz,
            };
        }

        private static bool SameCappingGradeGrid(LandfillCappingGradeGrid a, LandfillCappingGradeGrid b) =>
            math.all(a.Resolution == b.Resolution) && math.all(a.Scale == b.Scale) && math.all(a.Offset == b.Offset);

         private void CheckCappingGradeOutline(Entity site)
        {
            Require(EM.HasComponent<LandfillFirstCoverProgress>(site) &&
                EM.HasBuffer<LandfillPreparationOutline>(site), "The recorded grading outline is unavailable");
            var source = EM.GetComponentData<LandfillFirstCoverProgress>(site).Source;
            var nodes = EM.GetBuffer<LandfillPreparationOutline>(site, true);
            var outline = new List<float3>(nodes.Length);
            foreach (var node in nodes) outline.Add(node.Position);
            Require(source != Entity.Null && PreparationOutlineMatches(site, source, outline),
                "The landfill boundary changed after grading");
        }

        private bool BeginCappingTerrainReview(Entity site, bool resume = true)
        {
            if (!NeedsCappingTerrainReview(site)) return false;
            m_CappingTerrainFailures.Remove(site);
            try
            {
                CheckCappingGradeOutline(site);
                var grid = ReadCappingGradeGrid();
                Require(!EM.HasComponent<LandfillCappingGradeGrid>(site) ||
                    SameCappingGradeGrid(grid, EM.GetComponentData<LandfillCappingGradeGrid>(site)),
                    "The terrain grid changed after grading");
                var cells = EM.GetBuffer<LandfillOutwardGradeCell>(site, true);
                var first = cells[0].Pixel;
                var last = first;
                foreach (var cell in cells)
                {
                    first = math.min(first, cell.Pixel);
                    last = math.max(last, cell.Pixel);
                }
                var patches = LandfillOutwardTerrainPatch.Partition(cells.AsNativeArray().ToArray());
                Require(math.all(first >= 1) && math.all(last < grid.Resolution - 1),
                    "A recorded grading sample is outside the terrain grid");
                var bounds = LandfillOutwardTerrainPatch.BoundsOf(patches[0]);
                m_CappingTerrainReview = new CappingTerrainReview
                {
                    Site = site, Resume = resume, First = bounds.First, Size = bounds.Size, Grid = grid, Patches = patches,
                    Request = LandfillOutwardTerrainPatch.RequestBase(m_Terrain, bounds.First, bounds.Size),
                    Deadline = UnityEngine.Time.realtimeSinceStartupAsDouble + CappingTerrainReviewSeconds,
                };
            }
            catch (InvalidOperationException error)
            {
                BlockCappingTerrainReview(site, resume, error.Message);
            }
            return true;
        }

        private void UpdateCappingTerrainReview()
        {
            var review = m_CappingTerrainReview;
            Entity site = review.Site;
            if (!HasCappingPlan(site) || m_Closure.GetPhase(site) != LandfillLifecyclePhase.Capping)
            {
                m_CappingTerrainReview = null;
                return;
            }
            if (!review.Request.done && UnityEngine.Time.realtimeSinceStartupAsDouble < review.Deadline) return;
            m_CappingTerrainReview = null;
            try
            {
                Require(review.Request.done && !review.Request.hasError, "The game did not return the grading height samples");
                CheckCappingGradeOutline(site);
                Require(SameCappingGradeGrid(review.Grid, ReadCappingGradeGrid()), "The terrain grid changed during the height check");
                var heights = review.Request.GetData<ushort>();
                Require(heights.Length == review.Size.x * review.Size.y, "The grading height samples are incomplete");
                var cells = EM.GetBuffer<LandfillOutwardGradeCell>(site, true);
                foreach (var point in review.Patches[review.Patch])
                {
                    var local = point.Pixel - review.First;
                    review.Samples[point.Pixel] = heights[local.y * review.Size.x + local.x];
                }
                if (++review.Patch < review.Patches.Length)
                {
                    var bounds = LandfillOutwardTerrainPatch.BoundsOf(review.Patches[review.Patch]);
                    review.First = bounds.First;
                    review.Size = bounds.Size;
                    review.Request = LandfillOutwardTerrainPatch.RequestBase(m_Terrain, review.First, review.Size);
                    m_CappingTerrainReview = review;
                    return;
                }
                Require(cells.Length > 0 && review.Samples.Count == cells.Length, "The approved grading samples changed during the height check");
                var operations = EM.HasBuffer<LandfillGradingOperation>(site)
                    ? EM.GetBuffer<LandfillGradingOperation>(site, true) : default;
                bool named = operations.IsCreated && operations.Length == cells.Length;
                int changed = 0, largest = 0;
                double largestDelta = 0;
                for (int index = 0; index < cells.Length; index++)
                {
                    var cell = cells[index];
                    int expected = cell.RawBefore + cell.Units;
                    Require(review.Samples.TryGetValue(cell.Pixel, out var sampled) && (uint)expected <= ushort.MaxValue,
                        "A recorded grading sample changed during the height check");
                    double delta = (sampled - expected) / (double)review.Grid.Scale.y;
                    if (Math.Abs(delta) <= CappingGradeTolerance) continue;
                    changed++;
                    if (Math.Abs(delta) <= Math.Abs(largestDelta)) continue;
                    largest = index;
                    largestDelta = delta;
                }
                if (changed > 0)
                {
                    int location = named ? operations[largest].Location : 0;
                    string area = location > 0 ? $"Edge {location}" : location < 0 ? $"Corner {-location}" : "the recorded grading area";
                    var point = (float2)cells[largest].Pixel / review.Grid.Scale.xz - review.Grid.Offset.xz;
                    string direction = largestDelta > 0 ? "higher" : "lower";
                    throw new InvalidOperationException(FormattableString.Invariant(
                        $"Terrain near {area} is {Math.Abs(largestDelta):F2} m {direction} than the approved grade at X {point.x:F0}, Z {point.y:F0}. {changed:N0} grading samples exceed 0.5 m"));
                }
                Mod.log.Info($"CAPPING_GRADE_CHECK site={site} resume={review.Resume} result=clear samples={cells.Length}");
                if (review.Resume) RestoreCapping(site);
                else if (site == m_CappingFacility && m_CappingStep == CappingStep.Starting) QueueCoverStart(site);
            }
            catch (InvalidOperationException error)
            {
                BlockCappingTerrainReview(site, review.Resume, error.Message);
            }
        }

        private void BlockCappingTerrainReview(Entity site, bool resume, string reason)
        {
            string message = $"Capping paused for a terrain check. {reason.TrimEnd('.')}. Restore the affected ground and select Retry terrain check, or return to Operating to review the grade.";
            m_CappingTerrainFailures[site] = (resume, message);
            Mod.log.Warn($"CAPPING_GRADE_CHECK site={site} resume={resume} result=blocked reason={reason}");
            World.GetExistingSystemManaged<LandfillLifecycleUISystem>()?.Notify(site, LandfillNotice.EngineeringBlocked, message);
        }
    }
}
