using System;
using System.Collections.Generic;
using Game.Simulation;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    // Optional future conversion work above the recorded finished cap.
    internal static class LandfillConversionSoilPlan
    {
        internal enum Purpose { Smooth, FillGap, LevelPad }

        // MinHeight is in game world metres. Blend takes place inside Boundary.
        internal readonly struct Zone
        {
            internal readonly Purpose Work;
            internal readonly IReadOnlyList<float2> Boundary;
            internal readonly double MinHeight;
            internal readonly float BlendWidth;

            internal Zone(Purpose work, IReadOnlyList<float2> boundary, double minHeight, float blendWidth)
            {
                Work = work;
                Boundary = boundary;
                MinHeight = minHeight;
                BlendWidth = blendWidth;
            }
        }

        internal static LandfillOutwardGradeCell[] Plan(TerrainHeightData terrain,
            IReadOnlyList<LandfillOutwardGradeCell> finishedCap, IReadOnlyList<Zone> approvedZones,
            double maxRaise, out double soilVolume)
        {
            if (!terrain.isCreated || math.any(terrain.scale <= 0) || finishedCap.Count == 0 ||
                !double.IsFinite(maxRaise) || maxRaise <= 0)
                throw new InvalidOperationException("The recorded capped grade and a positive conversion fill limit are required.");

            foreach (var zone in approvedZones)
            {
                if (zone.Boundary.Count < 3 || !float.IsFinite(zone.BlendWidth) || zone.BlendWidth < 0 ||
                    !Enum.IsDefined(typeof(Purpose), zone.Work) ||
                    (zone.Work != Purpose.Smooth && !double.IsFinite(zone.MinHeight)))
                    throw new InvalidOperationException("An approved conversion soil zone is invalid.");
                foreach (var point in zone.Boundary)
                    if (!math.all(math.isfinite(point)))
                        throw new InvalidOperationException("An approved conversion soil zone has an invalid boundary.");
            }

            var baseline = new Dictionary<int2, ushort>(finishedCap.Count);
            foreach (var sample in finishedCap) baseline.Add(sample.Pixel, sample.RawBefore);
            var changes = new List<LandfillOutwardGradeCell>();
            long totalUnits = 0;
            foreach (var sample in finishedCap)
            {
                float2 point = (float2)sample.Pixel / terrain.scale.xz - terrain.offset.xz;
                double height = sample.RawBefore / (double)terrain.scale.y - terrain.offset.y;
                double lift = 0;
                double? padLift = null;
                foreach (var zone in approvedZones)
                {
                    if (!LandfillOutwardCornerGrade.InsideRing(zone.Boundary, point)) continue;
                    double blend = zone.BlendWidth == 0 ? 1 : math.saturate(DistanceToBoundary(zone.Boundary, point) / zone.BlendWidth);
                    double needed = zone.Work == Purpose.Smooth
                        ? AverageNearbyHeight(sample.Pixel, sample.RawBefore, baseline) / terrain.scale.y - terrain.offset.y - height
                        : zone.MinHeight - height;
                    if (zone.Work == Purpose.LevelPad && blend >= 1)
                    {
                        if (needed < -.5 / terrain.scale.y || needed > maxRaise)
                            throw new InvalidOperationException("The approved level pad cannot be built within the cap protection and fill limits.");
                        if (padLift.HasValue && Math.Abs(padLift.Value - needed) > .5 / terrain.scale.y)
                            throw new InvalidOperationException("Two approved level pads have conflicting target heights.");
                        padLift = needed;
                    }
                    lift = Math.Max(lift, Math.Min(maxRaise, needed) * blend);
                }
                if (padLift.HasValue && lift - padLift.Value > .5 / terrain.scale.y)
                    throw new InvalidOperationException("Another soil zone would raise an approved level pad above its target.");
                double units = Math.Min(Math.Floor(maxRaise * terrain.scale.y), Math.Round(lift * terrain.scale.y));
                if (units <= 0) continue;
                if (sample.RawBefore + units > ushort.MaxValue)
                    throw new InvalidOperationException("A conversion soil target exceeds the native terrain height range.");
                var cell = sample;
                cell.Units = (int)units;
                changes.Add(cell);
                totalUnits += cell.Units;
            }
            soilVolume = totalUnits / ((double)terrain.scale.x * terrain.scale.y * terrain.scale.z);
            return changes.ToArray();
        }

        private static double AverageNearbyHeight(int2 pixel, ushort height, IReadOnlyDictionary<int2, ushort> baseline)
        {
            int sum = height, count = 1;
            for (int z = -2; z <= 2; z++)
            for (int x = -2; x <= 2; x++)
                if ((x != 0 || z != 0) && baseline.TryGetValue(pixel + new int2(x, z), out ushort nearby))
                {
                    sum += nearby;
                    count++;
                }
            return (double)sum / count;
        }

        internal static float DistanceToBoundary(IReadOnlyList<float2> ring, float2 point)
        {
            float nearest = float.PositiveInfinity;
            for (int i = 0; i < ring.Count; i++)
            {
                float2 start = ring[i], offset = ring[(i + 1) % ring.Count] - start;
                float length = math.lengthsq(offset);
                float t = length > 0 ? math.saturate(math.dot(point - start, offset) / length) : 0;
                nearest = math.min(nearest, math.distancesq(point, start + t * offset));
            }
            return math.sqrt(nearest);
        }
    }
}
