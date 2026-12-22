using System;
using System.Collections.Generic;
using Game.Simulation;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    // Future capping terrain pass. Use the approved main, shoulder and corner cover
    // rings, and persist the captured baseline and completed stage before wiring writes.
    internal static class LandfillCappingTerrainDepth
    {
        // Same vertical thicknesses as the Capping materials estimate, in stage order.
        private static readonly double[] StagedDepths = { 0, .20, .203, .353, .603, .603 };
        private static readonly double[] SingleDepths = { 0, .12 };
        private const int TileWidth = 64;

        internal static double Depth(bool staged, int completedLayers, bool legacy = false)
        {
            if (staged && legacy && completedLayers == 2) return .35;
            var depths = staged ? StagedDepths : SingleDepths;
            if ((uint)completedLayers >= depths.Length) throw new ArgumentOutOfRangeException(nameof(completedLayers));
            return depths[completedLayers];
        }

        // Capture after grading and before any cover terrain is added. Each native
        // sample belongs to the footprint only once, even where cover surfaces overlap.
        internal static LandfillOutwardGradeCell[] Capture(TerrainSystem system, TerrainHeightData terrain,
            IReadOnlyList<IReadOnlyList<float2>> approvedRings)
        {
            if (!terrain.isCreated || math.any(terrain.scale <= 0) || approvedRings.Count == 0)
                throw new InvalidOperationException("A surveyed cap footprint and native terrain are required.");

            var tiles = new Dictionary<int2, HashSet<int2>>();
            foreach (var ring in approvedRings)
            {
                if (ring.Count < 3) throw new InvalidOperationException("An approved cover ring is incomplete.");
                float2 low = new float2(float.PositiveInfinity), high = new float2(float.NegativeInfinity);
                foreach (var point in ring)
                {
                    if (!math.all(math.isfinite(point))) throw new InvalidOperationException("An approved cover ring is invalid.");
                    float2 gridPoint = (point + terrain.offset.xz) * terrain.scale.xz;
                    low = math.min(low, gridPoint);
                    high = math.max(high, gridPoint);
                }
                int2 first = (int2)math.ceil(low), last = (int2)math.floor(high);
                if (math.any(first < 1) || math.any(last >= terrain.resolution.xz - 1))
                    throw new InvalidOperationException("The cap footprint reaches the native terrain boundary.");
                for (int z = first.y; z <= last.y; z++)
                for (int x = first.x; x <= last.x; x++)
                {
                    var pixel = new int2(x, z);
                    float2 point = (float2)pixel / terrain.scale.xz - terrain.offset.xz;
                    if (!LandfillOutwardCornerGrade.InsideRing(ring, point)) continue;
                    int2 tile = pixel / TileWidth;
                    if (!tiles.TryGetValue(tile, out var samples)) tiles.Add(tile, samples = new HashSet<int2>());
                    samples.Add(pixel);
                }
            }
            if (tiles.Count == 0) throw new InvalidOperationException("The approved cap has no native terrain samples.");

            var baseline = new List<LandfillOutwardGradeCell>();
            foreach (var tile in tiles)
            {
                int2 first = tile.Key * TileWidth;
                int2 size = math.min(new int2(TileWidth), terrain.resolution.xz - first);
                ushort[] heights = LandfillOutwardTerrainPatch.ReadBase(system, first, size);
                foreach (int2 pixel in tile.Value)
                {
                    int2 local = pixel - first;
                    baseline.Add(new LandfillOutwardGradeCell {
                        Pixel = pixel, RawBefore = heights[local.y * size.x + local.x]
                    });
                }
            }
            return baseline.ToArray();
        }

        // Prepare every tile before applying any of them. Previous and target depth
        // are both relative to the original grade, so retries and reset use the same base.
        internal static LandfillOutwardTerrainPatch[] PrepareStage(TerrainSystem system, TerrainHeightData terrain,
            IReadOnlyList<LandfillOutwardGradeCell> baseline, bool staged, int previousLayers, int targetLayers,
            out double materialVolume, bool legacy = false)
        {
            if (!terrain.isCreated || math.any(terrain.scale <= 0) || baseline.Count == 0)
                throw new InvalidOperationException("The original graded cap terrain is unavailable.");
            double previousDepth = Depth(staged, previousLayers, legacy), targetDepth = Depth(staged, targetLayers, legacy);
            materialVolume = (targetDepth - previousDepth) * baseline.Count / ((double)terrain.scale.x * terrain.scale.z);
            int previous = (int)Math.Round(previousDepth * terrain.scale.y);
            int target = (int)Math.Round(targetDepth * terrain.scale.y);
            if (target == previous) return Array.Empty<LandfillOutwardTerrainPatch>();

            var stage = new List<LandfillOutwardGradeCell>(baseline.Count);
            foreach (var sample in baseline)
            {
                int observed = sample.RawBefore + previous, planned = sample.RawBefore + target;
                if (observed > ushort.MaxValue || planned > ushort.MaxValue)
                    throw new InvalidOperationException("The recorded cover depth exceeds the native height range.");
                stage.Add(new LandfillOutwardGradeCell {
                    Pixel = sample.Pixel, RawBefore = (ushort)observed, Units = target - previous
                });
            }
            return PreparePatches(system, terrain, stage);
        }

        internal static LandfillOutwardTerrainPatch[] PreparePatches(TerrainSystem system, TerrainHeightData terrain,
            IReadOnlyList<LandfillOutwardGradeCell> changes)
        {
            var tiles = new Dictionary<int2, List<LandfillOutwardGradeCell>>();
            foreach (var cell in changes)
            {
                int2 tile = cell.Pixel / TileWidth;
                if (!tiles.TryGetValue(tile, out var cells)) tiles.Add(tile, cells = new List<LandfillOutwardGradeCell>());
                cells.Add(cell);
            }
            var patches = new List<LandfillOutwardTerrainPatch>(tiles.Count);
            foreach (var cells in tiles.Values)
                patches.Add(new LandfillOutwardTerrainPatch(system, terrain, cells.ToArray()));
            return patches.ToArray();
        }
    }
}
