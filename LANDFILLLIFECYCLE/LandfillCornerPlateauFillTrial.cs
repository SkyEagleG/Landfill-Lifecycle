#if LANDFILL_PREPARATION_TRIAL
using System;
using Unity.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Colossal.Mathematics;
using Game.Areas;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Simulation;
using Unity.Entities;
using Unity.Mathematics;
using SubLane = Game.Net.SubLane;

namespace LANDFILLLIFECYCLE
{
    public sealed partial class LandfillPreparationTrial
    {
        private const string PlateauFillCells = "plateau-candidate-cells.csv";
        private bool TestsPlateauFill => FullCornerCapacity &&
            (m_LivePlateauTestCells != null || File.Exists(Output(PlateauFillCells)) || File.Exists(Output(AutomaticOutwardCells)));
        private Dictionary<int2, (float Height, int Units)> m_LivePlateauTestCells;
        private bool m_ConnectedPlateauExterior;

        private LandfillCornerFinish ConnectPlateauExterior(LandfillCornerFinish corner,
            DynamicBuffer<LandfillPreparationOutline> outline, ref TerrainHeightData terrain)
        {
            int incoming = (corner.Node + outline.Length - 1) % outline.Length;
            int outgoing = (corner.Node + 1) % outline.Length;
            if (!TestsPlateauFill || m_LivePlateauTestCells == null || corner.Surface.Length < 3 || !corner.Dirt ||
                m_ApprovedTimedDraft.Choices[incoming * 3] != 2 || m_ApprovedTimedDraft.Choices[corner.Node * 3] != 2)
                return corner;

            var nodes = EntityManager.GetBuffer<Game.Areas.Node>(m_WasteArea, true);
            var triangles = EntityManager.GetBuffer<Triangle>(m_WasteArea, true);
            var exterior = new List<float2>();
            foreach (var pixel in m_LivePlateauTestCells.Keys)
            {
                float2 point = (float2)pixel / terrain.scale.xz - terrain.offset.xz;
                if (!AreaUtils.IntersectArea(AtPhysicalPoint(point), .001f, nodes, triangles))
                    exterior.Add(point);
            }

            corner = LandfillOutwardCornerGrade.ConnectExterior(corner,
                outline.AsNativeArray().ToArray().Select(node => node.Position.xz).ToArray(), exterior, out int covered);
            m_ConnectedPlateauExterior = true;
            Log($"PLATEAU_EXTERIOR_CONNECTED surfacePoints={corner.Surface.Length} fencePoints={corner.Fence.Length} exteriorCovered={covered}/{exterior.Count}");
            return corner;
        }

        private IEnumerable<(Entity Lane, string Name, string Methods, Curve Curve)> PlateauLanes()
        {
            var prefabs = World.GetExistingSystemManaged<PrefabSystem>();
            var lanes = EntityManager.GetBuffer<SubLane>(m_WasteArea, true);
            for (int i = 0; i < lanes.Length; i++)
            {
                var item = lanes[i];
                Entity lane = item.m_SubLane;
                if (!EntityManager.Exists(lane) || EntityManager.HasComponent<Deleted>(lane) ||
                    EntityManager.HasComponent<LandfillTimedFencePiece>(lane) || !EntityManager.HasComponent<Curve>(lane)) continue;
                string prefab = prefabs.GetPrefab<PrefabBase>(EntityManager.GetComponentData<PrefabRef>(lane)).name;
                if (prefab == "Connection Lane" || prefab == "FenceIndustrialHigh02")
                    yield return (lane, prefab, item.m_PathMethods.ToString(), EntityManager.GetComponentData<Curve>(lane));
            }
        }

        private void ReadPlateauAccessGround(ref TerrainHeightData terrain)
        {
            var rows = new List<string> { "x,z,heightM" };
            foreach (var lane in PlateauLanes())
            {
                if (lane.Name != "Connection Lane") continue;
                for (int i = 0; i <= 8; i++)
                {
                    float3 point = MathUtils.Position(lane.Curve.m_Bezier, i / 8f);
                    float y = TerrainUtils.SampleHeight(ref terrain, point);
                    rows.Add(FormattableString.Invariant($"{point.x:R},{point.z:R},{y:R}"));
                }
            }
            Require(rows.Count == 10, "The plateau test needs one original access lane with nine ground checks.");
            File.WriteAllLines(Output("plateau-access-ground.csv"), rows);
        }

        private bool TryVerifyPlateauProtection(string stage, string[] expected, ref string[] observed)
        {
            if (stage != "grade-Graded" && stage != "single-mound-grade" && stage != "before-corner-fence") return false;
            var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
            float accessGroundChange = 0;
            foreach (string row in File.ReadLines(Output("plateau-access-ground.csv")).Skip(1))
            {
                string[] fields = row.Split(',');
                float Field(int index) => float.Parse(fields[index], CultureInfo.InvariantCulture);
                float height = TerrainUtils.SampleHeight(ref terrain, new float3(Field(0), 0, Field(1)));
                accessGroundChange = math.max(accessGroundChange, math.abs(height - Field(2)));
            }
            if (accessGroundChange >= .05f)
            {
                Log($"PLATEAU_ACCESS_GROUND_CHANGED stage={stage} maxChangeM={accessGroundChange:F5}");
                return false;
            }

            var outline = EntityManager.GetBuffer<LandfillPreparationOutline>(m_Facility, true);
            float2 node = outline[3].Position.xz;
            var allowedFences = new HashSet<string>(StringComparer.Ordinal);
            var removed = expected.Except(observed).ToArray();
            var added = new HashSet<string>(observed.Except(expected), StringComparer.Ordinal);
            if (removed.Length != added.Count || removed.Length > 3) return false;
            var laneChanges = new List<(Entity Lane, Curve Curve)>();
            float maxAccessMove = 0, maxFenceMove = 0;
            foreach (string original in removed)
            {
                if (original.StartsWith("cut=", StringComparison.Ordinal) ||
                    !ReadCornerCurveHeights(original, out string key, out float[] before)) return false;
                bool access = original.StartsWith("Connection Lane|", StringComparison.Ordinal);
                var curve = ParseCornerFenceCurve(original.Substring(original.IndexOf('|', original.IndexOf('|') + 1) + 1));
                if (!access && !SameTimedEndpoints(curve, node, outline[2].Position.xz) &&
                    !SameTimedEndpoints(curve, node, outline[0].Position.xz)) return false;
                string match = null;
                float movement = 0;
                foreach (string candidate in added)
                {
                    if (!ReadCornerCurveHeights(candidate, out string other, out float[] after) || other != key) continue;
                    if (match != null) return false;
                    match = candidate;
                    for (int i = 0; i < before.Length; i++) movement = math.max(movement, math.abs(after[i] - before[i]));
                }
                if (match == null || movement > (access ? 1.25f : 4f)) return false;
                added.Remove(match);
                if (!access)
                {
                    allowedFences.Add(original);
                    allowedFences.Add(match);
                    maxFenceMove = math.max(maxFenceMove, movement);
                    continue;
                }
                Entity accessLane = Entity.Null;
                foreach (var lane in PlateauLanes())
                {
                    if ($"{lane.Name}|{lane.Methods}|{DescribeFenceCurve(lane.Curve.m_Bezier)}" != match) continue;
                    if (accessLane != Entity.Null) return false;
                    accessLane = lane.Lane;
                }
                if (accessLane == Entity.Null) return false;
                laneChanges.Add((accessLane, new Curve { m_Bezier = curve, m_Length = MathUtils.Length(curve) }));
                maxAccessMove = math.max(maxAccessMove, movement);
            }
            foreach (var item in laneChanges) EntityManager.SetComponentData(item.Lane, item.Curve);
            observed = ReadTimedProtected();
            var remaining = new HashSet<string>(expected.Except(observed), StringComparer.Ordinal);
            remaining.UnionWith(observed.Except(expected));
            if (!remaining.SetEquals(allowedFences)) return false;
            if (stage != m_LastPlateauProtectionStage || laneChanges.Count > 0)
                Log($"PLATEAU_PROTECTION stage={stage} accessRestored={laneChanges.Count} accessGroundDeltaM={accessGroundChange:F5} accessCurveRestoredM={maxAccessMove:F5} approvedFenceRiseM={maxFenceMove:F5}");
            m_LastPlateauProtectionStage = stage;
            return true;
        }
        private string m_LastPlateauProtectionStage;

        private Dictionary<int2, (float Height, int Units)> ReadPlateauTestCells()
        {
            if (!TestsPlateauFill) return null;
            if (m_LivePlateauTestCells != null) return m_LivePlateauTestCells;
            var cells = new Dictionary<int2, (float Height, int Units)>();
            using var reader = File.OpenText(Output(AutomaticallyFitsOutwardCorner ? AutomaticOutwardCells : PlateauFillCells));
            Require(reader.ReadLine() == "pixelX,pixelZ,baselineM,addHeightUnits", "Invalid plateau packet header.");
            while (reader.ReadLine() is string row)
            {
                var fields = row.Split(',');
                Require(fields.Length == 4, "Invalid plateau packet row.");
                int x = int.Parse(fields[0], CultureInfo.InvariantCulture);
                int z = int.Parse(fields[1], CultureInfo.InvariantCulture);
                float height = float.Parse(fields[2], CultureInfo.InvariantCulture);
                int units = int.Parse(fields[3], CultureInfo.InvariantCulture);
                var pixel = new int2(x, z);
                Require(math.isfinite(height) && units > 0 && units < 256 && !cells.ContainsKey(pixel),
                    "The plateau packet contains a duplicate or invalid topsoil cell.");
                cells.Add(pixel, (height, units));
            }
            Require(AutomaticallyFitsOutwardCorner ? cells.Count > 0 : cells.Count == 352,
                "The plateau witness differs from the surveyed terrain.");
            return cells;
        }

        private void VerifyPlateauFill(string stage)
        {
            var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
            var cells = m_LivePlateauTestCells ??= ReadPlateauTestCells();
            float maxError = 0;
            var rows = new List<string> { "pixelX,pixelZ,expectedM,observedM" };
            foreach (var cell in cells)
            {
                float2 point = new float2(cell.Key.x, cell.Key.y) / terrain.scale.xz - terrain.offset.xz;
                float actual = TerrainUtils.SampleHeight(ref terrain, AtPhysicalPoint(point));
                float expected = cell.Value.Height + cell.Value.Units / terrain.scale.y;
                maxError = math.max(maxError, math.abs(actual - expected));
                rows.Add(FormattableString.Invariant($"{cell.Key.x},{cell.Key.y},{expected:R},{actual:R}"));
            }
            File.WriteAllLines(Output($"plateau-surface-{stage}.csv"), rows);
            Require(maxError < .125f, $"The visible plateau differs from its approved profile by {maxError:F3} m ({stage}).");
            var outline = EntityManager.GetBuffer<LandfillPreparationOutline>(m_Facility, true);
            float2 corner = outline[3].Position.xz;
            float2 inward = math.normalizesafe(math.normalizesafe(outline[2].Position.xz - corner) +
                math.normalizesafe(outline[0].Position.xz - corner));
            float previous = float.PositiveInfinity, reverse = 0f;
            var profile = new List<string> { "distanceInsideM,observedM" };
            for (int distance = 28; distance >= -7; distance--)
            {
                float height = TerrainUtils.SampleHeight(ref terrain, AtPhysicalPoint(corner + inward * distance));
                reverse = math.max(reverse, height - previous);
                previous = height;
                profile.Add(FormattableString.Invariant($"{distance},{height:R}"));
            }
            File.WriteAllLines(Output($"plateau-center-profile-{stage}.csv"), profile);
            Require(reverse < .25f, $"The center profile rose {reverse:F3} m on its way down to the toe ({stage}).");
            Log($"PLATEAU_FILL_VERIFIED stage={stage} samples={cells.Count} maxHeightErrorM={maxError:F5} centerMaxReverseM={reverse:F5}");
        }

        private List<Bezier4x3> FitPlateauFence(List<Bezier4x3> route)
        {
            var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
            var fitted = new List<Bezier4x3>();
            for (int i = 0; i < route.Count; i++)
            {
                var curve = route[i];
                float length = math.distance(curve.a.xz, curve.d.xz);
                if ((i == 0 || i == route.Count - 1) && length > 104f)
                {
                    float fraction = 104f / length;
                    float first = i == 0 ? 1f - fraction : 0f;
                    float last = i == 0 ? 1f : fraction;
                    if (first > 0) fitted.Add(MathUtils.Cut(curve, new Bounds1(0, first)));
                    for (int part = 0; part < 16; part++)
                    {
                        var piece = MathUtils.Cut(curve, new Bounds1(math.lerp(first, last, part / 16f),
                            math.lerp(first, last, (part + 1) / 16f)));
                        fitted.Add(FitPlateauFenceSpan(ref terrain, piece));
                    }
                    if (last < 1) fitted.Add(MathUtils.Cut(curve, new Bounds1(last, 1)));
                }
                else fitted.Add(FitPlateauFenceSpan(ref terrain, curve));
            }
            Require(fitted.Count <= new LandfillCornerFenceHold().Replacements.Capacity,
                "The refitted plateau fence exceeds the route capacity.");
            Log($"PLATEAU_FENCE_REFIT originalSpans={route.Count} newSpans={fitted.Count} sameHorizontalRoute=True");
            return fitted;
        }

        private Bezier4x3 FitPlateauFenceSpan(ref TerrainHeightData terrain, Bezier4x3 span) => new Bezier4x3(
            FitPlateauFencePoint(ref terrain, span.a), FitPlateauFencePoint(ref terrain, span.b),
            FitPlateauFencePoint(ref terrain, span.c), FitPlateauFencePoint(ref terrain, span.d));

        private float3 FitPlateauFencePoint(ref TerrainHeightData terrain, float3 point)
        {
            int2 pixel = PhysicalPixel(ref terrain, point.xz);
            for (int z = -1; z <= 1; z++)
                for (int x = -1; x <= 1; x++)
                    if (m_LivePlateauTestCells.ContainsKey(pixel + new int2(x, z)))
                    {
                        point.y = TerrainUtils.SampleHeight(ref terrain, point);
                        return point;
                    }
            return point;
        }
    }
}
#endif
