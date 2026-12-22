#if LANDFILL_PREPARATION_TRIAL
using System;
using System.Globalization;
using System.IO;
using Game.Areas;
using Game.Simulation;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    public sealed partial class LandfillPreparationTrial
    {
        private const string PerimeterGroundReservationFile = "perimeter-ground-reservation.txt";
        private const string PerimeterGroundGridFile = "perimeter-ground-grid.csv";
        private const int PerimeterGroundBlendCells = 2;

        private struct PerimeterGroundReservation
        {
            internal int Node;
            internal float Ground;
            internal int2 Lower;

            internal int DistanceFromSupport(int2 pixel) =>
                math.cmax(math.max(0, math.max(Lower - pixel, pixel - (Lower + 1))));

            internal float CutFactor(int2 pixel) =>
                math.saturate((float)DistanceFromSupport(pixel) / PerimeterGroundBlendCells);
        }

        private bool HasPerimeterGroundReservation() =>
            m_PerimeterCornerTrial && File.Exists(Output(PerimeterGroundReservationFile));

        private PerimeterGroundReservation ReadPerimeterGroundReservation(ref TerrainHeightData terrain)
        {
            string[] fields = File.ReadAllText(Output(PerimeterGroundReservationFile)).Trim().Split(',');
            int node = 0;
            Require(fields.Length == 4 && int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out node) &&
                node > 0, "The protected landfill area node was not specified.");
            float ReadMetres(int index) => float.Parse(fields[index], NumberStyles.Float, CultureInfo.InvariantCulture);
            float2 fixedPosition = new float2(ReadMetres(1), ReadMetres(2));
            float fixedGround = ReadMetres(3);
            var nodes = EntityManager.GetBuffer<Node>(m_WasteArea, true);
            Require(node <= nodes.Length && math.all(math.isfinite(fixedPosition)) && math.isfinite(fixedGround),
                "The protected landfill area node is invalid.");
            var native = nodes[node - 1];
            Require(math.distance(native.m_Position.xz, fixedPosition) <= .01f && native.m_Elevation == float.MinValue,
                "The protected area node no longer matches the original terrain-following node.");
            Require(math.abs(native.m_Position.y - fixedGround) < CornerDesignHeightTolerance &&
                math.abs(TerrainUtils.SampleHeight(ref terrain, native.m_Position) - fixedGround) < CornerDesignHeightTolerance,
                "The native support is outside the reserved original ground height tolerance.");
            int2 lower = (int2)math.floor(TerrainUtils.ToHeightmapSpace(ref terrain, native.m_Position).xz);
            Require(math.all(lower >= 0) && math.all(lower + 1 < terrain.resolution.xz),
                "The reserved ground support is outside the native heightmap.");
            return new PerimeterGroundReservation { Node = node, Ground = fixedGround, Lower = lower };
        }

        private string DescribePerimeterGroundGrid(ref TerrainHeightData terrain, PerimeterGroundReservation reservation)
        {
            float2 world = PhysicalWorld(ref terrain, reservation.Lower);
            return FormattableString.Invariant(
                $"{reservation.Node},{reservation.Lower.x},{reservation.Lower.y},{world.x:R},{world.y:R},{1f / terrain.scale.x:R},{1f / terrain.scale.z:R},{PerimeterGroundBlendCells},{reservation.Ground:R}");
        }

        private void ExportPerimeterGroundGrid()
        {
            var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
            var reservation = ReadPerimeterGroundReservation(ref terrain);
            File.WriteAllLines(Output(PerimeterGroundGridFile),
                new[] { "node,pixelX,pixelZ,worldX,worldZ,stepX,stepZ,blendCells,groundM", DescribePerimeterGroundGrid(ref terrain, reservation) });
        }

        private PerimeterGroundReservation? ValidatePerimeterGroundGrid(ref TerrainHeightData terrain)
        {
            if (!HasPerimeterGroundReservation()) return null;
            var reservation = ReadPerimeterGroundReservation(ref terrain);
            string[] grid = File.ReadAllLines(Output(PerimeterGroundGridFile));
            Require(grid.Length == 2 && grid[1] == DescribePerimeterGroundGrid(ref terrain, reservation),
                "The approved ground reservation no longer matches the native terrain grid.");
            return reservation;
        }

        private void VerifyPerimeterGroundGrid(string stage)
        {
            if (!HasPerimeterGroundReservation()) return;
            var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
            var reservation = ValidatePerimeterGroundGrid(ref terrain).Value;
            var node = EntityManager.GetBuffer<Node>(m_WasteArea, true)[reservation.Node - 1];
            Log($"PERIMETER_RESERVED_GROUND_VERIFIED stage={stage} node={reservation.Node} originalY={reservation.Ground:F5} nativeY={node.m_Position.y:F5}");
        }
    }
}
#endif
