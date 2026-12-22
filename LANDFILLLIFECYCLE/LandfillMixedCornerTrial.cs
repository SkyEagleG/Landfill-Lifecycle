#if LANDFILL_PREPARATION_TRIAL
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Game.Areas;
using Game.Simulation;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    public sealed partial class LandfillPreparationTrial
    {
        private const string MixedCornerCells = "mixed-corner-cells.csv";
        private bool IsMixedCornerTrial => m_PerimeterCornerTrial &&
            (AutomaticallyFitsOutwardCorner || HasEditorEarthworkPlan || File.Exists(Output(MixedCornerCells)));
        private bool IsSharedEarthworkTrial => IsMixedCornerTrial && (HasEditorEarthworkPlan || File.Exists(Output("shared-earthwork-draft.txt")));
        private bool IsMixedHybridTrial => IsMixedCornerTrial && File.Exists(Output("mixed-hybrid-trial.txt"));
        private bool IsInteriorDonorTrial => IsMixedCornerTrial && File.Exists(Output("mixed-interior-donor-trial.txt"));
        private bool IsThreeShoulderTrial => IsInteriorDonorTrial && File.Exists(Output("mixed-three-shoulder-trial.txt"));
        private int MixedMoundCount => FullCornerCapacity || IsInteriorDonorTrial ? 0 : IsMixedHybridTrial ? 3 : 1;
        internal bool UsesMixedCornerTrial(Unity.Entities.Entity site, int treatment) =>
            UsesTimedButton(site) && IsMixedCornerTrial &&
            (IsSharedEarthworkTrial ? treatment == 2 || treatment == 4 : treatment == (IsMixedHybridTrial ? 4 : 2));
        internal bool UsesMixedHybridTrial(Unity.Entities.Entity site) => UsesTimedButton(site) && (IsMixedHybridTrial || IsSharedEarthworkTrial);

        private bool IsMixedCornerDraft(LandfillPreparationDraft draft)
        {
            if (FullCornerCapacity)
                return draft.Choices.Length == 12 && draft.Choices[0] == 0 &&
                    Enumerable.Range(1, 3).All(edge => draft.Choices[edge * 3] == 0 || draft.Choices[edge * 3] == 2) &&
                    Enumerable.Range(1, 3).Any(edge => draft.Choices[edge * 3] == 2);
            if (IsSharedEarthworkTrial)
                return MatchesSharedEarthworkDraft(draft);
            if (draft.Choices.Length != 12 || draft.Choices[0] != 0) return false;
            bool hybrid = IsMixedHybridTrial;
            bool MatchesShoulder(int edge, int first, int last) => draft.Choices[edge * 3] == (hybrid ? 4 : 2) &&
                draft.Choices[edge * 3 + 1] == 9 && draft.Choices[edge * 3 + 2] == (hybrid ? 4 : 3) + 6 * (first + 512 * last);
            if (IsThreeShoulderTrial)
            {
                if (File.Exists(Output("mixed-corner4-outward-trial.txt")))
                    return !hybrid && MatchesShoulder(1, 3, 21) && MatchesShoulder(2, 3, 26) && MatchesShoulder(3, 0, 23);
                return hybrid ? MatchesShoulder(1, 2, 24) && MatchesShoulder(2, 2, 24) && MatchesShoulder(3, 2, 24) :
                    MatchesShoulder(1, 3, 22) && MatchesShoulder(2, 3, 23) && MatchesShoulder(3, 11, 23);
            }
            if (draft.Choices[9] != 0) return false;
            if (IsInteriorDonorTrial)
                return MatchesShoulder(1, 2, 22) && MatchesShoulder(2, 3, 26);
            return draft.Choices[3] == 3 && LandfillPreparationSystem.DraftRatio(draft.Choices[4]) == 3 &&
                LandfillPreparationSystem.DraftMoundCount(draft.Choices[4]) == MixedMoundCount &&
                draft.Choices[5] / 6 == 0 && LandfillPreparationSystem.DraftRatio(draft.Choices[7]) == 2 &&
                (IsMixedHybridTrial ? draft.Choices[6] == 4 && draft.Choices[8] == 4 :
                    draft.Choices[6] == 2 && draft.Choices[8] / 6 == 14 + 512 * 25);
        }

        private bool TestsCorner4Outward => IsThreeShoulderTrial && File.Exists(Output("mixed-corner4-outward-trial.txt"));
        private static bool IsMixedGroundProbe(int region) => region == 4 || region == 5 || region >= 10 && region <= 12;

        private void PlanMixedCornerWork(float2[] outline)
        {
            Require(IsMixedCornerDraft(m_ApprovedTimedDraft) && !EntityManager.HasBuffer<LandfillGradingSubsection>(m_Facility),
                "The mixed test needs the surveyed Edge 2 and Edge 3 plan.");
            if (AutomaticallyFitsOutwardCorner)
            {
                PlanAutomaticOutwardWork(outline);
                return;
            }
            var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
            var water = m_PhysicalWater.GetSurfaceData(out var readyWater);
            readyWater.Complete();
            Require(terrain.isCreated && terrain.scale.y > 0 && water.isCreated && water.hasDepths,
                "The mixed plan needs live terrain and water samples.");
            var reservation = ValidatePerimeterGroundGrid(ref terrain);
            Require(reservation.HasValue, "The shared corner ground needs its original support grid.");
            var plateauCells = ReadPlateauTestCells();
            var nodes = EntityManager.GetBuffer<Node>(m_WasteArea, true);
            var triangles = EntityManager.GetBuffer<Triangle>(m_WasteArea, true);
            var patchGroups = new Dictionary<int2, List<(int2 Pixel, int Region, int Delta, int Edge, int Before)>>();
            var unique = new HashSet<int2>();
            bool hybrid = IsMixedHybridTrial;
            bool donor = IsInteriorDonorTrial;
            bool third = IsThreeShoulderTrial;
            bool shared = IsSharedEarthworkTrial;
            var footprints = shared ? ReadSharedEarthworkFootprints(outline) : null;
            bool editor = HasEditorEarthworkPlan;
            var rows = editor ? File.ReadLines(Output(EditorEarthworkPlan)).Skip(2) : File.ReadLines(Output(MixedCornerCells)).Skip(1);
            foreach (string line in rows)
            {
                var values = line.Split(',').Select(value => int.Parse(value, CultureInfo.InvariantCulture)).ToArray();
                Require(values.Length == (editor ? 6 : shared ? 5 : 4), "An approved mixed cell is incomplete.");
                var pixel = new int2(values[0], values[1]);
                int region = values[2], delta = values[3];
                int edge = shared ? values[4] : -1;
                Require(math.all(pixel >= 1) && math.all(pixel < terrain.resolution.xz - 1) && unique.Add(pixel) &&
                    (editor && region == 13 || region >= 0 && region <=
                        (TestsCorner4Outward ? 12 : third || shared ? 11 : donor ? 10 : hybrid ? 9 : 5)) && Math.Abs((long)delta) < 2048 &&
                    (!shared || (IsMixedGroundProbe(region) ? edge == -1 : (region <= 3 || editor && region == 13) &&
                        edge >= 0 && edge < outline.Length)) &&
                    (!donor || region == 2 || region == 3 || region == 9 || third && region == 7 || IsMixedGroundProbe(region)) &&
                    (IsMixedGroundProbe(region) ? delta == 0 : region % 2 == 0 ? delta < 0 : delta > 0),
                    "An approved mixed cell is duplicated or invalid.");
                var block = 1 + (pixel - 1) / 24 * 24;
                if (!patchGroups.TryGetValue(block, out var cells))
                    patchGroups.Add(block, cells = new List<(int2, int, int, int, int)>());
                cells.Add((pixel, region, delta, edge, editor ? values[5] : -1));
            }
            Require(unique.Count > 30 && unique.Count < 4000, "The approved mixed cell count is unexpected.");
            if (shared) VerifySharedEarthworkBudget(patchGroups.Values.SelectMany(cells => cells).Select(cell => (cell.Delta, cell.Edge)));
            var probes = new List<string> { "pixelX,pixelZ,region,raw,heightM" };
            var patches = new List<RatioPatch>();
            var units = new int[10];
            int importedUnits = 0;
            float clearance = math.length(.5f / terrain.scale.xz);
            m_CornerCutRegions = new Dictionary<int2, int>();
            foreach (var block in patchGroups)
            {
                var patch = ReadRatioPatch(ref terrain, block.Key, math.min(block.Key + 23, terrain.resolution.xz - 2));
                foreach (var cell in block.Value)
                {
                    int2 local = cell.Pixel - patch.Min;
                    int index = local.y * patch.Size.x + local.x;
                    float2 point = RatioPatchPoint(ref terrain, patch, index);
                    Require(cell.Before < 0 || cell.Before ==
                        terrain.heights[cell.Pixel.y * terrain.resolution.x + cell.Pixel.x],
                        "Terrain changed after approval. Resurvey the landfill and approve the plan again.");
                    if (IsMixedGroundProbe(cell.Region))
                    {
                        probes.Add(FormattableString.Invariant(
                            $"{cell.Pixel.x},{cell.Pixel.y},{cell.Region},{patch.Before[index]},{patch.ComposedBefore[index]:R}"));
                        continue;
                    }
                    bool inside = AreaUtils.IntersectArea(AtPhysicalPoint(point), .001f, nodes, triangles);
                    bool crestFill = editor && cell.Region == 13;
                    bool approvedPlateauFill = plateauCells != null && plateauCells.TryGetValue(cell.Pixel, out _);
                    Require((plateauCells == null ? inside == (cell.Delta < 0 || crestFill) : approvedPlateauFill && cell.Delta > 0) &&
                        (!crestFill || cell.Delta > 0 && m_ApprovedTimedDraft.Choices[cell.Edge * 3] == 2) &&
                        reservation.Value.DistanceFromSupport(cell.Pixel) > 0,
                        "A mixed grade cell crosses the original outline or the reserved corner ground.");
                    if (approvedPlateauFill)
                    {
                        var approved = plateauCells[cell.Pixel];
                        Require(approved.Units == cell.Delta && math.abs(approved.Height - patch.ComposedBefore[index]) < .025f,
                            $"The live plateau differs from the approved topsoil cell at {cell.Pixel}. Expected {approved.Height:F3} m, found {patch.ComposedBefore[index]:F3} m.");
                    }
                    if (shared)
                        Require(footprints[cell.Edge].Contains(point, cell.Delta < 0, crestFill),
                            $"A grade cell falls outside its approved slope on Edge {cell.Edge + 1}.");
                    Require(m_Preparation.PhysicalPerimeterCellClear(m_Facility, point, clearance, out string obstacle),
                        $"Live survey clearance failed at {cell.Pixel}. {obstacle}");
                    Require(WaterUtils.SampleDepth(ref water, AtPhysicalPoint(point)) < .05f,
                        $"Live water overlaps a proposed change at {cell.Pixel}.");
                    if (donor && cell.Delta < 0)
                    {
                        float baseHeight = patch.Before[index] / terrain.scale.y - terrain.offset.y;
                        float depth = -cell.Delta / terrain.scale.y;
                        Require(depth <= 1.25f && patch.ComposedBefore[index] - depth >= baseHeight + .499f,
                            $"The interior cut reaches the underlying terrain at {cell.Pixel}.");
                    }
                    int height = patch.Before[index] + cell.Delta;
                    Require(height >= 0 && height <= ushort.MaxValue, "The mixed grade exceeds the native height range.");
                    patch.After[index] = (ushort)height;
                    units[crestFill ? 3 : cell.Region] += math.abs(cell.Delta);
                    if (editor && cell.Delta > 0 && m_ApprovedTimedDraft.Choices[cell.Edge * 3] == 2)
                        importedUnits += cell.Delta;
                    if (cell.Delta < 0) m_CornerCutRegions.Add(cell.Pixel, !donor && cell.Region == 2 ? 1 : 0);
                }
                patches.Add(patch);
            }
            if (FullCornerCapacity)
            {
                if (plateauCells != null)
                {
                    Require(plateauCells.Keys.All(unique.Contains), "The approved plateau cells are incomplete.");
                    m_LivePlateauTestCells = plateauCells;
                    ReadPlateauAccessGround(ref terrain);
                }
                double unitVolume = 1d / (terrain.scale.x * terrain.scale.y * terrain.scale.z);
                int fill = units[3] + units[7] + units[9];
                Require(units[2] == 0 && fill > 0 && EntityManager.HasBuffer<LandfillGradingTopsoil>(m_Facility),
                    "The full-capacity outward plan needs an approved imported-soil budget and no interior waste cut.");
                double quoted = EntityManager.GetBuffer<LandfillGradingTopsoil>(m_Facility, true)
                    .AsNativeArray().ToArray().Sum(line => line.Volume);
                Require(Math.Abs(quoted - fill * unitVolume) < .01, "The imported topsoil quote does not match the approved raster.");
                File.WriteAllLines(Output("mixed-protected-ground-baseline.csv"), probes);
                Log($"FULL_CORNER_IMPORT_PLAN fillM3={quoted:F3} cells={unique.Count} cutM3=0");
                CommitMultiEdgePlan(outline, ref terrain, patches, Array.Empty<int>(), Array.Empty<LandfillGradingMound>());
                return;
            }
            if (donor)
            {
                Require(units[2] > 0 && units[3] > 0 && units[9] > 0 && (!third || units[7] > 0) &&
                    units[2] == units[3] + units[9] + units[7],
                    "The interior cut and the approved shoulders do not balance.");
                File.WriteAllLines(Output("mixed-protected-ground-baseline.csv"), probes);
                float volumeScale = terrain.scale.x * terrain.scale.y * terrain.scale.z;
                Log($"INTERIOR_DONOR_BALANCED cutM3={units[2] / volumeScale:F3} edge2FillM3={units[3] / volumeScale:F3} edge3FillM3={units[9] / volumeScale:F3} edge4FillM3={units[7] / volumeScale:F3}");
                m_PerimeterWasteSources = new[] { "Interior cut" };
                CommitMultiEdgePlan(outline, ref terrain, patches, new[] { units[2] }, Array.Empty<LandfillGradingMound>());
                return;
            }
            Require(probes.Count > 2 && (shared ? units[0] + units[2] > 0 && units[1] + units[3] > 0 :
                units.Take(4).All(value => value > 0) && units[0] + units[6] + units[8] >= units[1] + units[7] + units[9]),
                "The recorded shared corner could not supply its approved fill.");
            if (editor)
            {
                double importedQuote = EntityManager.HasBuffer<LandfillGradingTopsoil>(m_Facility) ?
                    EntityManager.GetBuffer<LandfillGradingTopsoil>(m_Facility, true).AsNativeArray().ToArray().Sum(line => line.Volume) : 0;
                Require(ImportedGradingSoilMatches(importedQuote, importedUnits, ref terrain),
                    "The measured imported topsoil no longer matches the approved grade.");
            }
            int cornerCut = units[0] + units[6] + units[8], cornerFill = units[1] + units[7] + units[9];
            int surplus = cornerCut + units[2] - cornerFill - units[3] + importedUnits;
            Require(surplus > 0, "The approved shoulder exceeds the verified cut.");
            var mounds = EntityManager.GetBuffer<LandfillGradingMound>(m_Facility, true).AsNativeArray().ToArray();
            Require(mounds.Length == MixedMoundCount && mounds.All(mound => mound.Edge == 1 &&
                LandfillGradingFootprints.MoundFits(outline, mound.Center, mound.Radius)),
                "The mixed plan needs the full fitted receiving layout.");
            int share = surplus / mounds.Length;
            int remainder = surplus % mounds.Length;
            var moundPixels = new HashSet<int2>();
            for (int moundIndex = 0; moundIndex < mounds.Length; moundIndex++)
            {
                var mound = mounds[moundIndex];
                var patch = ReadRatioPatch(ref terrain, mound.Center - mound.Radius, mound.Center + mound.Radius);
                var weights = new double[patch.Before.Length];
                for (int index = 0; index < weights.Length; index++)
                {
                    float2 point = RatioPatchPoint(ref terrain, patch, index);
                    weights[index] = math.max(0f, 1f - math.distance(mound.Center, point) / mound.Radius);
                    if (weights[index] == 0d) continue;
                    int2 pixel = RatioPixel(patch, index);
                    Require(!unique.Contains(pixel) && moundPixels.Add(pixel) &&
                        AreaUtils.IntersectArea(AtPhysicalPoint(point), .02f, nodes, triangles) &&
                        m_Preparation.PhysicalPerimeterCellClear(m_Facility, point, clearance, out _) &&
                        WaterUtils.SampleDepth(ref water, AtPhysicalPoint(point)) < .05f,
                        "A receiving mound reaches another mound, an existing grade, water, or protected ground.");
                }
                DistributeRatioMound(patch, weights, share + (moundIndex < remainder ? 1 : 0), mound.Radius, terrain.scale.y);
                patches.Add(patch);
            }
            File.WriteAllLines(Output("mixed-protected-ground-baseline.csv"), probes);
            float scale = terrain.scale.x * terrain.scale.y * terrain.scale.z;
            if (hybrid)
                Log($"MIXED_FAR_JOINS node2CutM3={units[6] / scale:F3} node2FillM3={units[7] / scale:F3} node4CutM3={units[8] / scale:F3} node4FillM3={units[9] / scale:F3}");
            Log($"MIXED_CORNER_WASTE_FIRST cutM3={cornerCut / scale:F3} fillM3={cornerFill / scale:F3} shoulderFillM3={units[3] / scale:F3} interiorFillM3={surplus / scale:F3} mounds={mounds.Length}");
            if (shared && (cornerCut == 0 || units[2] == 0))
            {
                m_PerimeterWasteSources = new[] { cornerCut == 0 ? "Inward edge bodies" : "Corner joins" };
                foreach (int2 pixel in m_CornerCutRegions.Keys.ToArray()) m_CornerCutRegions[pixel] = 0;
                CommitMultiEdgePlan(outline, ref terrain, patches, new[] { cornerCut + units[2] }, mounds);
            }
            else
            {
                m_PerimeterWasteSources = new[] { shared ? "Corner joins" : hybrid ? "Three corner joins" : "Shared corner", "Inward edge body" };
                CommitMultiEdgePlan(outline, ref terrain, patches, new[] { cornerCut, units[2] }, mounds);
            }
        }

        private void VerifyMixedGround(string stage)
        {
            if (!IsMixedCornerTrial || AutomaticallyFitsOutwardCorner) return;
            var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
            var counts = new int[5];
            foreach (string line in File.ReadLines(Output("mixed-protected-ground-baseline.csv")).Skip(1))
            {
                var fields = line.Split(',');
                int ReadInt(int index) => int.Parse(fields[index], CultureInfo.InvariantCulture);
                var pixel = new int2(ReadInt(0), ReadInt(1));
                var patch = ReadRatioPatch(ref terrain, pixel, pixel);
                float expected = float.Parse(fields[4], CultureInfo.InvariantCulture);
                Require(patch.Before[0] == ReadInt(3) && math.abs(patch.ComposedBefore[0] - expected) < .001f,
                    $"Protected ground moved at {pixel} ({stage}).");
                int region = ReadInt(2);
                Require(IsMixedGroundProbe(region), "The saved protection probe is invalid.");
                counts[region >= 10 ? region - 8 : region - 4]++;
            }
            Require(counts[0] > 0 && counts[1] > 0 &&
                (IsThreeShoulderTrial || IsSharedEarthworkTrial ? counts[2] == (TestsPlateauFill ? 12 : 16) && counts[3] > 0 : !IsInteriorDonorTrial || counts[2] == 4),
                "One or more protected areas are missing their ground checks.");
            if (TestsCorner4Outward)
            {
                Require(counts[4] > 0, "The Corner 4 fan is missing its baseline samples.");
                Log($"CORNER4_FAN_VERIFIED stage={stage} cells={counts[4]} rawExact=True composedToleranceM=.001");
            }
            Log($"MIXED_GROUND_VERIFIED stage={stage} waterCells={counts[0]} buildingCells={counts[1]} cornerCells={counts[2]} edge1Cells={counts[3]} rawExact=True composedToleranceM=.001");
        }

        private bool TryBalanceCorner4Donor(ref TerrainHeightData terrain, double cut, double fill, double cellArea)
        {
            double difference = fill - cut;
            double unitVolume = cellArea / terrain.scale.y;
            int units = (int)Math.Round(Math.Abs(difference) / unitVolume);
            if (units == 0 || Math.Abs(difference) > 8d) return false;
            int direction = difference > 0 ? -1 : 1;
            var selected = new List<(RatioPatch Patch, int Index)>();
            foreach (var patch in m_RatioPatches)
            {
                for (int index = 0; index < patch.After.Length && selected.Count < units; index++)
                {
                    int current = patch.After[index], next = current + direction;
                    if (next < 0 || next >= patch.Before[index] ||
                        !m_CornerCutRegions.ContainsKey(RatioPixel(patch, index)) ||
                        patch.PlannedAfter != null && current != patch.PlannedAfter[index]) continue;
                    float depth = (patch.Before[index] - next) / terrain.scale.y;
                    float underlying = patch.Before[index] / terrain.scale.y - terrain.offset.y;
                    if (depth <= 1.25f && patch.ComposedBefore[index] - depth >= underlying + .499f)
                        selected.Add((patch, index));
                }
            }
            if (selected.Count != units) return false;
            foreach (var item in selected)
            {
                item.Patch.PlannedAfter ??= (ushort[])item.Patch.After.Clone();
                item.Patch.After[item.Index] = (ushort)(item.Patch.After[item.Index] + direction);
            }
            Log($"CORNER4_DONOR_CORRECTION measuredCutM3={cut:F3} measuredFillM3={fill:F3} cells={units} changePerCellM={1f / terrain.scale.y:F5}");
            return true;
        }
    }
}
#endif
