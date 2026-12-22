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
        private void AddPerimeterReceivingPad(ref TerrainHeightData terrain, ref WaterSurfaceData<SurfaceWater> water,
            DynamicBuffer<Node> nodes, DynamicBuffer<Triangle> triangles, List<RatioPatch> patches,
            int2 lo, int2 hi, int[] regionUnits, float clearance, PerimeterGroundReservation? reservation)
        {
            int width = hi.x - lo.x + 1, height = hi.y - lo.y + 1;
            int At(int x, int z) => x + z * width;
            IEnumerable<int> Neighbors(int index)
            {
                int x = index % width, z = index / width;
                for (int nz = math.max(0, z - 1); nz <= math.min(height - 1, z + 1); nz++)
                for (int nx = math.max(0, x - 1); nx <= math.min(width - 1, x + 1); nx++)
                    if (nx != x || nz != z) yield return At(nx, nz);
            }

            int size = checked(width * height);
            var distance = Enumerable.Repeat(-1, size).ToArray();
            var queue = new List<int>(size);
            for (int z = 0; z < height; z++)
            for (int x = 0; x < width; x++)
            {
                int2 pixel = lo + new int2(x, z);
                float2 point = PhysicalWorld(ref terrain, pixel);
                if (x != 0 && z != 0 && x != width - 1 && z != height - 1 && !m_CornerCutRegions.ContainsKey(pixel) &&
                    (!reservation.HasValue || reservation.Value.DistanceFromSupport(pixel) > 0) &&
                    AreaUtils.IntersectArea(AtPhysicalPoint(point), .02f, nodes, triangles) &&
                    WaterUtils.SampleDepth(ref water, AtPhysicalPoint(point)) < .05f &&
                    m_Preparation.PhysicalPerimeterCellClear(m_Facility, point, clearance, out _)) continue;
                int index = At(x, z);
                distance[index] = 0;
                queue.Add(index);
            }
            for (int position = 0; position < queue.Count; position++)
            {
                int index = queue[position];
                foreach (int neighbor in Neighbors(index))
                {
                    if (distance[neighbor] >= 0) continue;
                    distance[neighbor] = distance[index] + 1;
                    queue.Add(neighbor);
                }
            }

            // Reserve two clear cell rings. The eight-neighbor distance also limits the change between adjacent cells.
            float span = 1f / math.max(terrain.scale.x, terrain.scale.z);
            int step = (int)math.floor(span * terrain.scale.y / 4f + .001f);
            int maximum = (int)math.floor(4f * terrain.scale.y);
            int[] capacity = distance.Select(rings => math.min(maximum, math.max(0, rings - 2) * step)).ToArray();
            int available = capacity.Sum();
            int demand = regionUnits.Sum();
            Require(step > 0 && demand > 0 && available >= demand, "The measured cuts exceed the surveyed receiving pad capacity.");
            double unitVolume = 1d / (terrain.scale.x * terrain.scale.y * terrain.scale.z);
            var ledger = new List<string> { "source,cutUnits,cutM3,receiver,remainingCapacityM3" };
            int remaining = available;
            for (int region = 0; region < regionUnits.Length; region++)
            {
                remaining -= regionUnits[region];
                string source = m_PerimeterWasteSources[region];
                ledger.Add(FormattableString.Invariant($"{source},{regionUnits[region]},{regionUnits[region] * unitVolume:F3},Shared interior pad,{remaining * unitVolume:F3}"));
                Log($"CORNER_WASTE_RESERVED source={source} units={regionUnits[region]} m3={regionUnits[region] * unitVolume:F3} remainingCapacityUnits={remaining}");
            }
            File.WriteAllLines(Output("corner-waste-ledger.csv"), ledger);

            double fraction = (double)demand / available;
            int[] fill = capacity.Select(units => (int)Math.Floor(units * fraction)).ToArray();
            int residual = demand - fill.Sum();
            foreach (int index in Enumerable.Range(0, size).Where(i => fill[i] < capacity[i])
                .OrderByDescending(i => capacity[i] * fraction - fill[i]))
            {
                if (residual == 0) break;
                if (Neighbors(index).Any(neighbor => fill[index] + 1 - fill[neighbor] > step)) continue;
                fill[index]++;
                residual--;
            }
            Require(residual == 0 && fill.Sum() == demand, "The receiving pad could not conserve the cut after native height rounding.");
            for (int index = 0; index < size; index++)
                Require(fill[index] <= capacity[index] && Neighbors(index).All(neighbor => math.abs(fill[index] - fill[neighbor]) <= step),
                    "The rounded receiving pad exceeds the added-height or grade limit.");

            var cells = new List<string> { "pixelX,pixelZ,addedHeightM" };
            for (int z = lo.y; z <= hi.y; z += 24)
            for (int x = lo.x; x <= hi.x; x += 24)
            {
                var origin = new int2(x, z);
                var patch = ReadRatioPatch(ref terrain, origin, math.min(origin + 23, hi));
                int before = cells.Count;
                for (int index = 0; index < patch.Before.Length; index++)
                {
                    int2 pixel = RatioPixel(patch, index);
                    int units = fill[At(pixel.x - lo.x, pixel.y - lo.y)];
                    if (units == 0) continue;
                    Require(!m_CornerCutRegions.ContainsKey(pixel) && patch.Before[index] + units <= ushort.MaxValue,
                        "A receiving pad cell overlaps a cut or exceeds native terrain height.");
                    patch.After[index] += (ushort)units;
                    cells.Add(FormattableString.Invariant($"{pixel.x},{pixel.y},{units / terrain.scale.y:F5}"));
                }
                if (cells.Count > before) patches.Add(patch);
            }
            File.WriteAllLines(Output("perimeter-pad-cells.csv"), cells);
            Log($"PERIMETER_RECEIVING_PAD cells={cells.Count - 1} areaM2={(cells.Count - 1) / (terrain.scale.x * terrain.scale.z):F2} capacityM3={available * unitVolume:F3} fillM3={demand * unitVolume:F3} maxAddedHeightM={fill.Max() / terrain.scale.y:F3} clearCellRings=2");
        }
    }
}
#endif
