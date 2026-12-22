#if LANDFILL_PREPARATION_TRIAL
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Game.Simulation;
using Unity.Entities;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    public sealed partial class LandfillPreparationTrial
    {
        private const string AutomaticOutwardCells = "automatic-outward-cells.csv";
        private bool AutomaticallyFitsOutwardCorner => FullCornerCapacity && !File.Exists(Output(MixedCornerCells));
        private uint m_AutomaticOutwardSurvey;
        private int[] m_AutomaticOutwardChoices;
        private string m_AutomaticOutwardSaveFailure;

        internal bool OffersAutomaticOutwardGrade(Entity site) => UsesTimedButton(site) && AutomaticallyFitsOutwardCorner;

        internal void RecordAutomaticOutwardSaveFailure(Entity site, string reason)
        {
            if (OffersAutomaticOutwardGrade(site) && m_SecondSiteDraftQueued)
                m_AutomaticOutwardSaveFailure = reason;
        }

        internal string PrepareAutomaticOutwardGrade(LandfillPreparationDraft draft, out string soil, out string finish)
        {
            soil = finish = null;
            try
            {
                float2[] outline = EntityManager.GetBuffer<LandfillPreparationOutline>(m_Facility, true)
                    .AsNativeArray().ToArray().Select(point => point.Position.xz).ToArray();
                Require(LandfillOutwardCornerGrade.TrySelectJoin(draft, outline, out int join),
                    "The connected solver needs two outward grades that meet at one shared corner.");
                var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
                var cells = LandfillOutwardCornerGrade.FitLive(ref terrain, outline, join, draft, out var normals, out var runs,
                    message => Log($"{message}"));
                var water = m_PhysicalWater.GetSurfaceData(out var waterReady);
                waterReady.Complete();
                Require(water.isCreated && water.hasDepths, "Wait for the water survey before approving the outward grade.");
                float clearance = math.length(.5f / terrain.scale.xz);
                foreach (var cell in cells)
                {
                    float2 point = (float2)cell.Key / terrain.scale.xz - terrain.offset.xz;
                    Require(m_Preparation.PhysicalPerimeterCellClear(m_Facility, point, clearance, out string obstacle),
                        $"The fitted outward grade reaches protected ground. {obstacle}");
                    Require(WaterUtils.SampleDepth(ref water, AtPhysicalPoint(point)) < .05f,
                        "The fitted outward grade reaches water.");
                }
                double volume = cells.Values.Sum(row => row.Units) / ((double)terrain.scale.x * terrain.scale.y * terrain.scale.z);
                soil = FormattableString.Invariant($"{-(join + 1)},{volume:R}");
                var corner = LandfillOutwardCornerGrade.BuildCorner(join, outline[join], normals, runs);
                string Path(IEnumerable<float2> points) => string.Join(",", points.Select(point =>
                    FormattableString.Invariant($"{point.x:R},{point.y:R}")));
                finish = FormattableString.Invariant($"{join}/1/{Path(corner.Surface)}/{Path(corner.Fence)}");
                m_AutomaticOutwardSurvey = draft.Survey;
                m_AutomaticOutwardChoices = Enumerable.Range(0, draft.Choices.Length).Select(i => draft.Choices[i]).ToArray();
                m_LivePlateauTestCells = cells.ToDictionary(row => row.Key, row => (row.Value.Height, row.Value.Units));
                Log($"AUTOMATIC_OUTWARD_APPROVED survey={draft.Survey} topsoilM3={volume:F3} inputs=live-terrain");
                return "";
            }
            catch (InvalidOperationException error)
            {
                return error.Message;
            }
        }

        private void PlanAutomaticOutwardWork(float2[] outline)
        {
            var draft = m_ApprovedTimedDraft;
            var cells = m_LivePlateauTestCells;
            Require(cells != null && draft.Survey == m_AutomaticOutwardSurvey &&
                Enumerable.Range(0, draft.Choices.Length).Select(i => draft.Choices[i]).SequenceEqual(m_AutomaticOutwardChoices),
                "The working grade needs a current survey and approval.");
            var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
            var water = m_PhysicalWater.GetSurfaceData(out var waterReady);
            waterReady.Complete();
            Require(water.isCreated && water.hasDepths && terrain.isCreated, "The working grade needs live terrain and water.");
            var reservation = ValidatePerimeterGroundGrid(ref terrain);
            float clearance = math.length(.5f / terrain.scale.xz);
            var patches = new List<RatioPatch>();
            foreach (var block in cells.GroupBy(cell => 1 + (cell.Key - 1) / 24 * 24))
            {
                var patch = ReadRatioPatch(ref terrain, block.Key, math.min(block.Key + 23, terrain.resolution.xz - 2));
                foreach (var cell in block)
                {
                    int2 local = cell.Key - patch.Min;
                    int index = local.y * patch.Size.x + local.x;
                    float2 point = RatioPatchPoint(ref terrain, patch, index);
                    Require(!reservation.HasValue || reservation.Value.DistanceFromSupport(cell.Key) > 0,
                        "The fitted slope would move the reserved landfill ground.");
                    Require(math.abs(patch.ComposedBefore[index] - cell.Value.Height) < .025f,
                        "Ground changed after the survey. Review the grading plan before starting.");
                    Require(m_Preparation.PhysicalPerimeterCellClear(m_Facility, point, clearance, out string obstacle) &&
                        WaterUtils.SampleDepth(ref water, AtPhysicalPoint(point)) < .05f,
                        $"Ground clearance changed after the survey. {obstacle}");
                    int height = patch.Before[index] + cell.Value.Units;
                    Require(height <= ushort.MaxValue, "The proposed grade exceeds the native terrain height.");
                    patch.After[index] = (ushort)height;
                }
                patches.Add(patch);
            }
            VerifyPlateauCapQuote();
            ReadPlateauAccessGround(ref terrain);

            // This is a post-approval witness for reload only. Construction uses the in-memory live fit.
            File.WriteAllLines(Output(AutomaticOutwardCells), new[] { "pixelX,pixelZ,baselineM,addHeightUnits" }
                .Concat(cells.Select(cell => FormattableString.Invariant(
                    $"{cell.Key.x},{cell.Key.y},{cell.Value.Height:R},{cell.Value.Units}"))));
            CommitMultiEdgePlan(outline, ref terrain, patches, Array.Empty<int>(), Array.Empty<LandfillGradingMound>());
        }
    }
}
#endif
