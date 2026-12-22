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
        private string[] m_PerimeterWasteSources;

        private static bool IsWholeInwardPerimeter(LandfillPreparationDraft draft)
        {
            if (draft.Choices.Length < 9) return false;
            for (int index = 0; index < draft.Choices.Length; index += 3)
                if (draft.Choices[index] != 3 || LandfillPreparationSystem.DraftRatio(draft.Choices[index + 1]) < 2 ||
                    draft.Choices[index + 2] / 6 != 0)
                    return false;
            return true;
        }

        private void PlanPerimeterRatioWork(float2[] outline)
        {
            Require(IsWholeInwardPerimeter(m_ApprovedTimedDraft) && !EntityManager.HasBuffer<LandfillGradingSubsection>(m_Facility),
                "The perimeter trial needs exactly one whole inward grade for each edge.");
            int count = outline.Length;
            float winding = math.sign(outline.Select((point, index) =>
                math.cross(new float3(point, 0f), new float3(outline[(index + 1) % count], 0f)).z).Sum());
            var profiles = m_Preparation.ReadSurveyGradeProfiles(m_Facility);
            var grades = Enumerable.Range(0, count).Select(edge =>
                ReadAdjacentGrade(outline, edge, winding, profiles, sharedAtStart: true, wholePerimeter: true)).ToArray();
            Require(grades.All(grade => math.dot(grades[(grade.Edge + count - 1) % count].Along, grade.Inward) < -.05f),
                "This perimeter test needs a convex join at every landfill area node.");
            var distances = new List<string> { "edge,ratio,lengthM,minimumAlongM,inwardRunM,startReserveM,endReserveM,startAngleDeg" };
            foreach (var grade in grades)
            {
                var previous = grades[(grade.Edge + count - 1) % count];
                float angle = math.degrees(math.acos(math.clamp(math.dot(-previous.Along, grade.Along), -1f, 1f)));
                distances.Add(FormattableString.Invariant($"{grade.Edge + 1},1:{grade.Ratio},{grade.Length:F3},{grade.MinimumLength:F3},{grade.Run:F3},{grade.First.Reserve:F3},{grade.Last.Reserve:F3},{angle:F2}"));
            }
            File.WriteAllLines(Output("perimeter-minimum-distances.csv"), distances);

            var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
            var water = m_PhysicalWater.GetSurfaceData(out var readyWater);
            readyWater.Complete();
            Require(terrain.isCreated && terrain.scale.y > 0 && water.isCreated && water.hasDepths,
                "Terrain or water sampling is unavailable.");
            var reservation = ValidatePerimeterGroundGrid(ref terrain);
            var nodes = EntityManager.GetBuffer<Node>(m_WasteArea, true);
            var triangles = EntityManager.GetBuffer<Triangle>(m_WasteArea, true);
            int2 lo = PhysicalPixel(ref terrain, outline.Aggregate(math.min)) - 1;
            int2 hi = PhysicalPixel(ref terrain, outline.Aggregate(math.max)) + 1;
            var patches = new List<RatioPatch>();
            var unitsByRegion = new int[count * 2];
            var overlaps = new int[count];
            var protectedCells = new HashSet<string>();
            int excluded = 0, reservedCutPixels = 0;
            float clearance = math.length(.5f / terrain.scale.xz);
            m_CornerCutRegions = new Dictionary<int2, int>();
            for (int z = lo.y; z <= hi.y; z += 24)
            for (int x = lo.x; x <= hi.x; x += 24)
            {
                var origin = new int2(x, z);
                var patch = ReadRatioPatch(ref terrain, origin, math.min(origin + 23, hi));
                bool changed = false;
                for (int index = 0; index < patch.Before.Length; index++)
                {
                    float2 point = RatioPatchPoint(ref terrain, patch, index);
                    int deepest = 0, firstEdge = -1, region = -1, sharedNode = -1;
                    foreach (var grade in grades)
                    {
                        int units = grade.Cut(ref terrain, point, patch.ComposedBefore[index], out bool first, out bool last);
                        if (units <= 0) continue;
                        if (firstEdge >= 0)
                        {
                            Require(sharedNode < 0, "Three inward strips reach one terrain cell. Increase the receiving area's width.");
                            sharedNode = (firstEdge + 1) % count == grade.Edge ? grade.Edge :
                                (grade.Edge + 1) % count == firstEdge ? firstEdge : -1;
                            Require(sharedNode >= 0, "Opposing inward strips overlap. Increase the landfill span.");
                        }
                        else firstEdge = grade.Edge;
                        if (units <= deepest) continue;
                        deepest = units;
                        region = first ? grade.Edge : last ? (grade.Edge + 1) % count : count + grade.Edge;
                    }
                    if (deepest <= 0 || !AreaUtils.IntersectArea(AtPhysicalPoint(point), .02f, nodes, triangles)) continue;
                    int2 pixel = RatioPixel(patch, index);
                    if (reservation.HasValue)
                    {
                        int allowed = (int)math.round(deepest * reservation.Value.CutFactor(pixel));
                        if (allowed < deepest) reservedCutPixels++;
                        if (allowed == 0) continue;
                        deepest = allowed;
                    }
                    if (!m_Preparation.PhysicalPerimeterCellClear(m_Facility, point, clearance, out string obstacle))
                    {
                        Require(obstacle.Length > 0, "The current constraint survey is unavailable.");
                        protectedCells.Add(obstacle);
                        excluded++;
                        continue;
                    }
                    Require(WaterUtils.SampleDepth(ref water, AtPhysicalPoint(point)) < .05f && deepest <= patch.Before[index],
                        "The perimeter cut reached wet ground or the native height limit.");
                    if (sharedNode >= 0)
                    {
                        overlaps[sharedNode]++;
                        region = sharedNode;
                    }
                    unitsByRegion[region] = checked(unitsByRegion[region] + deepest);
                    m_CornerCutRegions.Add(pixel, region);
                    patch.After[index] -= (ushort)deepest;
                    changed = true;
                }
                if (changed) patches.Add(patch);
            }
            Require(unitsByRegion.All(units => units > 0), "The selected survey does not yield a measurable cut at every corner and edge.");
            m_PerimeterWasteSources = Enumerable.Range(1, count).Select(index => $"Corner {index}")
                .Concat(Enumerable.Range(1, count).Select(index => $"Edge {index} body")).ToArray();
            Log($"PERIMETER_CORNER_UNION edges={count} overlappingByCorner={string.Join(",", overlaps)} uniqueCutPixels={m_CornerCutRegions.Count}");
            Log($"PERIMETER_PROTECTED_CELLS excluded={excluded} names={string.Join(";", protectedCells.OrderBy(name => name))}");
            if (reservation.HasValue)
                Log($"PERIMETER_GROUND_RESERVED node={reservation.Value.Node} supportCells=4 taperedCutCells={reservedCutPixels} originalY={reservation.Value.Ground:F5}");
            if (m_PerimeterPadTrial)
            {
                AddPerimeterReceivingPad(ref terrain, ref water, nodes, triangles, patches, lo, hi, unitsByRegion, clearance, reservation);
                CommitMultiEdgePlan(outline, ref terrain, patches, unitsByRegion, Array.Empty<LandfillGradingMound>());
            }
            else
                FinishMultiEdgePlan(outline, ref terrain, ref water, nodes, triangles, patches, unitsByRegion, m_PerimeterWasteSources);
        }
    }
}
#endif
