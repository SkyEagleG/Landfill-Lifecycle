using System;
using System.Collections.Generic;
using Colossal.Mathematics;
using Game.Areas;
using Game.Prefabs;
using Game.Simulation;
using Unity.Entities;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    public partial class LandfillSurfacePrototype
    {
        internal bool PreparationOutlineMatches(Entity facility, Entity surveyedArea, List<float3> outline) =>
            Source(facility) == surveyedArea && Matches(surveyedArea, outline);

        internal List<float3> ReadGradingPolygon(Entity facility, out Entity area)
        {
            area = Source(facility);
            Entity prefab = EM.GetComponentData<PrefabRef>(area).m_Prefab;
            Require(m_Prefabs.TryGetPrefab(prefab, out PrefabBase asset) && asset is LotPrefab &&
                asset.name == "Landfill Site Lot", "The preview requires a verified vanilla landfill lot.");
            Require(EM.HasComponent<Game.Areas.Area>(area) && EM.HasComponent<Game.Areas.Geometry>(area) &&
                EM.HasBuffer<Triangle>(area) && EM.GetBuffer<Triangle>(area, true).Length > 0 &&
                EM.HasBuffer<Game.Net.SubLane>(area), "The landfill outline or its native lanes are not available.");
            Require((EM.GetComponentData<Game.Areas.Area>(area).m_Flags & AreaFlags.Complete) != 0,
                "The landfill outline is still being edited.");
            var polygon = Ring(area);
            Validate(polygon, prefab);
            return polygon;
        }
    }

    public sealed partial class LandfillPreparationSystem
    {
        internal void ReadPreparationDesigns(Entity area, List<float3> ring, ref LandfillPreparationProject project)
        {
            var terrain = World.GetOrCreateSystemManaged<TerrainSystem>().GetHeightData(waitForPending: true);
            if (!terrain.isCreated || terrain.resolution.x <= 2)
                throw new InvalidOperationException("Terrain heights are still loading.");

            float2 min = ring[0].xz, max = min;
            foreach (var point in ring)
            {
                min = math.min(min, point.xz);
                max = math.max(max, point.xz);
            }
            if (math.cmax(max - min) > 1800f)
                throw new InvalidOperationException("This footprint is beyond the preview survey limit.");

            var protectedAreas = ReadPreparationProtection(new Bounds2(min - 160f, max + 160f), area);

            var water = World.GetOrCreateSystemManaged<WaterSystem>().GetSurfaceData(out var waterReady);
            waterReady.Complete();
            if (!water.isCreated) throw new InvalidOperationException("Water coverage is unavailable.");

            var first = (int2)math.ceil(TerrainUtils.ToHeightmapSpace(ref terrain, new float3(min.x, 0, min.y)).xz);
            var last = (int2)math.floor(TerrainUtils.ToHeightmapSpace(ref terrain, new float3(max.x, 0, max.y)).xz);
            float2 cell = 1f / terrain.scale.xz;
            // Rasterize protection once instead of walking the entire feature list per cell.
            int stride = last.x - first.x + 1;
            var blocked = new bool[checked(stride * (last.y - first.y + 1))];
            foreach (var feature in protectedAreas)
            {
                int2 lo = math.max(first,(int2)math.floor((feature.min + terrain.offset.xz) / cell - .5f));
                int2 hi = math.min(last,(int2)math.ceil((feature.max + terrain.offset.xz) / cell + .5f));
                for (int z=lo.y; z<=hi.y; z++)
                for (int x=lo.x; x<=hi.x; x++)
                {
                    int i=(z-first.y)*stride+x-first.x;
                    if (blocked[i]) continue;
                    float2 p=new float2(x,z)*cell-terrain.offset.xz;
                    blocked[i]=MathUtils.Intersect(feature,new Bounds2(p-cell*.5f,p+cell*.5f));
                }
            }
            var candidates = new List<(float3 Point, float Inward)>();
            for (int z = first.y; z <= last.y; z++)
            for (int x = first.x; x <= last.x; x++)
            {
                if (blocked[(z-first.y)*stride+x-first.x]) continue;
                float2 point = new float2(x, z) * cell - terrain.offset.xz;
                float inward = PreparationBoundaryDistance(ring, point);
                if (inward < 27f) continue;
                var location = new float3(point.x, 0f, point.y);
                if (WaterUtils.SampleDepth(ref water, location) > 0.05f) continue;
                location.y = TerrainUtils.SampleHeight(ref terrain, location);
                if (math.isfinite(location.y)) candidates.Add((location, inward));
            }

            float3 cut = default, interior = default, rim = default;
            float highestCut = float.MinValue, bestInterior = float.MaxValue, bestRim = float.MaxValue;
            foreach (var candidate in candidates)
            {
                if (candidate.Inward > 72f || candidate.Point.y <= highestCut) continue;
                highestCut = candidate.Point.y;
                cut = candidate.Point;
            }
            project.CellAreaM2 = cell.x * cell.y;
            project.InteriorCapArea = project.RimCapArea = project.AreaM2;
            if (highestCut == float.MinValue) return;

            foreach (var candidate in candidates)
            {
                float distance = math.distance(cut.xz, candidate.Point.xz);
                if (distance < 35f) continue;
                float score = math.abs(distance - 110f) + 2f * math.abs(candidate.Point.y - cut.y);
                if (candidate.Inward >= 85f && score < bestInterior)
                {
                    bestInterior = score;
                    interior = candidate.Point;
                }
                if (candidate.Inward <= 72f && score < bestRim)
                {
                    bestRim = score;
                    rim = candidate.Point;
                }
            }
            project.Cut = cut;
            if (bestInterior != float.MaxValue)
            {
                project.Interior = interior;
                project.InteriorUnits = Math.Max(1, (int)Math.Round(project.CellAreaM2 * 10d));
                project.InteriorCapArea = PreparationCapArea(ref terrain, project.AreaM2, cut, interior,
                    project.InteriorUnits / (10f * project.CellAreaM2), cell);
            }
            if (bestRim != float.MaxValue)
            {
                project.InnerRim = rim;
                project.RimUnits = Math.Max(1, (int)Math.Round(project.CellAreaM2 * 5d));
                project.RimCapArea = PreparationCapArea(ref terrain, project.AreaM2, cut, rim,
                    project.RimUnits / (10f * project.CellAreaM2), cell);
            }
        }

        private static float PreparationBoundaryDistance(List<float3> ring, float2 point)
        {
            bool inside = false;
            float nearest = float.MaxValue;
            float2 a = ring[ring.Count - 1].xz;
            foreach (var node in ring)
            {
                float2 b = node.xz;
                if ((a.y > point.y) != (b.y > point.y) &&
                    point.x < a.x + (b.x - a.x) * (point.y - a.y) / (b.y - a.y)) inside = !inside;
                nearest = math.min(nearest, MathUtils.DistanceSquared(new Line2.Segment(a, b), point, out _));
                a = b;
            }
            return inside ? math.sqrt(nearest) : -1f;
        }

        private static float PreparationCapArea(ref TerrainHeightData terrain, float area,
            float3 cut, float3 fill, float delta, float2 cell) =>
            area + PreparationAreaChange(ref terrain, cut, -delta, cell) +
            PreparationAreaChange(ref terrain, fill, delta, cell);

        private static float PreparationAreaChange(ref TerrainHeightData terrain, float3 center, float delta, float2 cell)
        {
            float2 half = cell * 0.5f;
            float area = 0f;
            var corners = new[] { -half, new float2(half.x, -half.y), half, new float2(-half.x, half.y) };
            float3 prior = new float3(center.x + corners[3].x, 0f, center.z + corners[3].y);
            prior.y = TerrainUtils.SampleHeight(ref terrain, prior);
            foreach (var offset in corners)
            {
                float3 next = new float3(center.x + offset.x, 0f, center.z + offset.y);
                next.y = TerrainUtils.SampleHeight(ref terrain, next);
                float3 raised = center + new float3(0f, delta, 0f);
                area += 0.5f * (math.length(math.cross(prior - raised, next - raised)) -
                    math.length(math.cross(prior - center, next - center)));
                prior = next;
            }
            return area;
        }
    }
}
