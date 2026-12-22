using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Colossal.Serialization.Entities;
using Game.Simulation;
using Unity.Entities;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    [InternalBufferCapacity(0)]
    public struct LandfillOutwardGradeCell : IBufferElementData, ISerializable
    {
        internal int2 Pixel;
        internal ushort RawBefore;
        internal float Height;
        internal int Units;
        // The serialized parallel operation buffer carries this value across saves.
        internal int Operation;
        // Only used while saving a draft. Persist separately to keep older cell records readable.
        internal byte SpreadTop;

        public void Serialize<T>(T writer) where T : IWriter
        {
            writer.Write(Pixel);
            writer.Write(RawBefore);
            writer.Write(Height);
            writer.Write(Units);
        }

        public void Deserialize<T>(T reader) where T : IReader
        {
            reader.Read(out Pixel);
            reader.Read(out RawBefore);
            reader.Read(out Height);
            reader.Read(out Units);
        }
    }

    [InternalBufferCapacity(0)]
    public struct LandfillSpreadTop : IBufferElementData, ISerializable
    {
        internal int2 Pixel;
        public void Serialize<T>(T writer) where T : IWriter => writer.Write(Pixel);
        public void Deserialize<T>(T reader) where T : IReader => reader.Read(out Pixel);
    }

    [InternalBufferCapacity(0)]
    public struct LandfillGradingOperation : IBufferElementData, ISerializable
    {
        internal int Location;
        public void Serialize<T>(T writer) where T : IWriter => writer.Write(Location);
        public void Deserialize<T>(T reader) where T : IReader => reader.Read(out Location);
    }

    public sealed partial class LandfillPreparationSystem
    {
        internal sealed class PlayerOutwardPlan
        {
            internal LandfillOutwardGradeCell[] Cells;
            internal LandfillGradingTopsoil[] Soil;
            internal LandfillCornerFinish Finish;
            internal float3 Scale, Offset;
            internal string Error;
            internal List<string> FitTrace = new List<string>();
        }

        internal int PlayerOutwardCellCount(Entity site) =>
            EntityManager.HasBuffer<LandfillOutwardGradeCell>(site)
                ? EntityManager.GetBuffer<LandfillOutwardGradeCell>(site, true).Length : 0;

        internal bool UsesPlayerOutwardFit(Entity site, LandfillPreparationDraft draft, out int node)
        {
            node = -1;
            return EntityManager.HasBuffer<LandfillPreparationOutline>(site) &&
                LandfillOutwardCornerGrade.TrySelectJoin(draft,
                    ReadGradingFootprint(EntityManager.GetBuffer<LandfillPreparationOutline>(site, true)), out node);
        }

        internal Task<PlayerOutwardPlan> CalculatePlayerOutwardPlan(Entity site, LandfillPreparationDraft draft, int node,
            bool preserveCorner = false)
        {
            if (!CurrentOutwardSurvey(site, draft))
                return Task.FromResult(new PlayerOutwardPlan { Error = "Conduct a plat survey before calculating the connected outward grade." });

            var terrainSystem = World.GetExistingSystemManaged<TerrainSystem>();
            var terrain = terrainSystem.GetHeightData(waitForPending: true);
            if (!terrain.isCreated || math.any(terrain.scale <= 0))
                return Task.FromResult(new PlayerOutwardPlan { Error = "Terrain heights are unavailable. Try the plat survey again." });
            var outline = ReadGradingFootprint(EntityManager.GetBuffer<LandfillPreparationOutline>(site, true));
            float3 scale = terrain.scale, offset = terrain.offset;
            int2 resolution = terrain.resolution.xz;
            try
            {
                var (first, last) = LandfillOutwardCornerGrade.SampleBounds(outline, node, draft, scale, offset, resolution);
                int2 size = last - first + 1;
                var heights = new float[size.x * size.y];
                var raw = new ushort[heights.Length];
                const int limit = LandfillOutwardTerrainPatch.MaximumSamples;
                int tileWidth = math.min(size.x, limit);
                int rows = limit / tileWidth;
                for (int y = 0; y < size.y; y += rows)
                for (int col = 0; col < size.x; col += tileWidth)
                {
                    int2 tile = new int2(math.min(tileWidth, size.x - col), math.min(rows, size.y - y));
                    var strip = LandfillOutwardTerrainPatch.ReadBase(terrainSystem, first + new int2(col, y), tile);
                    for (int row = 0; row < tile.y; row++)
                        Array.Copy(strip, row * tile.x, raw, (y + row) * size.x + col, tile.x);
                }
                for (int z = 0; z < size.y; z++)
                for (int x = 0; x < size.x; x++)
                {
                    int2 pixel = first + new int2(x, z);
                    float2 point = (float2)pixel / scale.xz - offset.xz;
                    int index = z * size.x + x;
                    heights[index] = TerrainUtils.SampleHeight(ref terrain, new float3(point.x, 0, point.y));
                }
                return Task.Run(() =>
                {
                    var plan = new PlayerOutwardPlan { Scale = scale, Offset = offset };
                    try
                    {
                        Dictionary<int2, (float Height, int Units, int Edge, int EdgeUnits)> cells;
                        try { cells = FitAndConnect(preserveCorner); }
                        catch (InvalidOperationException error) when (!preserveCorner)
                        {
                            plan.FitTrace.Add($"OUTWARD_FULL_CORNER_REJECTED node={node + 1} reason={error.Message}");
                            cells = FitAndConnect(preserveCorner: true);
                        }
                        plan.Cells = cells.OrderBy(cell => cell.Key.y).ThenBy(cell => cell.Key.x).Select(cell =>
                        {
                            return new LandfillOutwardGradeCell { Pixel = cell.Key, Height = cell.Value.Height,
                                Units = cell.Value.Units, RawBefore = raw[(cell.Key.y - first.y) * size.x + cell.Key.x - first.x],
                                Operation = cell.Value.Units != cell.Value.EdgeUnits ? -(node + 1) : cell.Value.Edge + 1 };
                        }).ToArray();
                        double unitsPerCubicMetre = (double)scale.x * scale.y * scale.z;
                        plan.Soil = cells.Values.GroupBy(cell => cell.Edge + 1)
                            .Select(edge => new LandfillGradingTopsoil { Location = edge.Key,
                                Volume = edge.Sum(cell => (long)cell.EdgeUnits) / unitsPerCubicMetre })
                            .Append(new LandfillGradingTopsoil { Location = -(node + 1),
                                Volume = cells.Values.Sum(cell => (long)(cell.Units - cell.EdgeUnits)) / unitsPerCubicMetre })
                            .Where(line => line.Volume > 0).OrderBy(line => line.Location).ToArray();
                        return plan;
                    }
                    catch (InvalidOperationException error)
                    {
                        plan.Error = error.Message;
                        return plan;
                    }

                    Dictionary<int2, (float Height, int Units, int Edge, int EdgeUnits)> FitAndConnect(bool preserveCorner)
                    {
                        var cells = LandfillOutwardCornerGrade.Fit(outline, node, draft, scale, offset, resolution,
                            Height, out var normals, out var runs, plan.FitTrace.Add, preserveCorner);
                        var exterior = cells.Select(cell => (Point: (float2)cell.Key / scale.xz - offset.xz, cell.Value.Edge))
                            .Where(row => !LandfillOutwardCornerGrade.InsideRing(outline, row.Point)).ToArray();
                        var corner = preserveCorner ? new LandfillCornerFinish { Node = node, Dirt = true, Shortened = true } :
                            LandfillOutwardCornerGrade.BuildCorner(node, outline[node], normals, runs);
                        plan.Finish = LandfillOutwardCornerGrade.ConnectExterior(corner, outline,
                            exterior.Select(row => row.Point).ToArray(), out int covered,
                            preserveCorner ? exterior.Select(row => row.Edge).ToArray() : null);
                        plan.FitTrace.Add($"OUTWARD_FOOTPRINT node={node + 1} exterior={exterior.Length} covered={covered}");
                        return cells;
                    }
                });

                double Height(float2 point)
                {
                    float2 local = (point + offset.xz) * scale.xz - first;
                    int2 pixel = (int2)math.floor(local);
                    int2 nearest = (int2)math.round(local);
                    if (math.all(nearest >= 0) && math.all(nearest < size) &&
                        math.all(math.abs(local - nearest) < .001f))
                        return heights[nearest.y * size.x + nearest.x];
                    if (math.any(pixel < 0) || math.any(pixel + 1 >= size)) return double.NaN;
                    float2 fraction = local - pixel;
                    int index = pixel.y * size.x + pixel.x;
                    return math.lerp(math.lerp(heights[index], heights[index + 1], fraction.x),
                        math.lerp(heights[index + size.x], heights[index + size.x + 1], fraction.x), fraction.y);
                }
            }
            catch (InvalidOperationException error)
            {
                return Task.FromResult(new PlayerOutwardPlan { Error = error.Message });
            }
        }

        private bool CurrentOutwardSurvey(Entity site, LandfillPreparationDraft draft) =>
            m_PlatScan == null && m_PlatSite == site && m_PlatSignature == draft.Survey && m_OutwardSurveyFeatures != null &&
            ReadDraftSurvey(site, out var project, out uint signature, out _) && signature == draft.Survey &&
            SurveyOutlineMatches(site, project.Area);

        internal string ReviewPlayerOutwardPlan(Entity site, LandfillPreparationDraft draft, PlayerOutwardPlan plan,
            out bool tryUnchangedCorner)
        {
            tryUnchangedCorner = false;
            foreach (string entry in plan.FitTrace) Mod.log.Info(entry);
            if (plan.Error != null) return plan.Error;
            if (!CurrentOutwardSurvey(site, draft)) return "The survey changed during calculation. Reopen the grading editor.";
            var terrain = World.GetExistingSystemManaged<TerrainSystem>().GetHeightData(waitForPending: true);
            if (!terrain.isCreated || math.any(terrain.scale != plan.Scale) || math.any(terrain.offset != plan.Offset))
                return "The native terrain grid changed. Conduct another plat survey.";
            string result = ReviewOutwardGround(plan.Cells, plan.Finish, ref terrain, m_OutwardSurveyFeatures, out bool conflict);
            tryUnchangedCorner = conflict && !plan.Finish.Shortened;
            return result;
        }

        private string ReviewOutwardGround(LandfillOutwardGradeCell[] cells, LandfillCornerFinish finish, ref TerrainHeightData terrain,
            System.Collections.Generic.List<PlatFeature> features, out bool footprintConflict, long? importedUnits = null,
            bool baselineFromReadback = false)
        {
            footprintConflict = false;
            var terrainSystem = World.GetExistingSystemManaged<TerrainSystem>();
            if (importedUnits.HasValue && cells.Sum(cell => (long)cell.Units) != importedUnits.Value)
                return "The saved cut, waste fill, and imported soil do not balance.";
            if (!baselineFromReadback)
            {
                try
                {
                    foreach (var patch in LandfillOutwardTerrainPatch.Partition(cells))
                        _ = new LandfillOutwardTerrainPatch(terrainSystem, terrain, patch);
                }
                catch (InvalidOperationException error) { return error.Message + " Conduct another plat survey before saving."; }
            }
            var water = World.GetExistingSystemManaged<WaterSystem>().GetSurfaceData(out var ready);
            ready.Complete();
            if (!water.isCreated || !water.hasDepths) return "Water data is unavailable. Conduct another plat survey.";
            float clearance = math.length(.5f / terrain.scale.xz);
            // Reuse a conservative local candidate list for nearby samples. Keep the
            // exact polygon test, feature ordering and per-feature blend offsets.
            var tiles = new Dictionary<int2,List<PlatFeature>>();
            float maxRadius = math.max(clearance, 1.42f);
            List<PlatFeature> Nearby(float2 point)
            {
                int2 tile = (int2)math.floor(point / 32f);
                if (tiles.TryGetValue(tile, out var nearby)) return nearby;
                nearby = new List<PlatFeature>();
                float2 low = (float2)tile * 32f;
                foreach (var feature in features)
                {
                    float pad = maxRadius + math.max(4f, feature.TerrainBlendWidth) + .01f;
                    if (math.all(feature.Bounds.max >= low - pad) && math.all(feature.Bounds.min <= low + 32f + pad))
                        nearby.Add(feature);
                }
                tiles.Add(tile, nearby);
                return nearby;
            }
            foreach (var cell in cells)
            {
                if (math.any(cell.Pixel < 1) || math.any(cell.Pixel >= terrain.resolution.xz - 1) ||
                    cell.Units == 0 || !importedUnits.HasValue && cell.Units < 0 || cell.Units < -cell.RawBefore ||
                    cell.Units > ushort.MaxValue - cell.RawBefore)
                    return "The saved grading sample is outside the native terrain limits.";
                float2 point = (float2)cell.Pixel / terrain.scale.xz - terrain.offset.xz;
                float3 position = new float3(point.x, 0, point.y);
                if (math.abs(TerrainUtils.SampleHeight(ref terrain, position) - cell.Height) >= .025f)
                    return "Ground changed during the fit. Conduct another plat survey before saving.";
                string conflict = OutwardSurveyConflict(Nearby(point), point, clearance, bankCut:cell.Units < 0 && importedUnits.HasValue);
                if (conflict != null || WaterUtils.SampleDepth(ref water, position) >= .05f)
                {
                    footprintConflict = true;
                    return $"The fitted grade reaches {conflict ?? "water"}.";
                }
            }
            for (int i = 1; i < finish.Fence.Length; i++)
            {
                float2 from = finish.Fence[i - 1], to = finish.Fence[i];
                int steps = Math.Max(1, (int)Math.Ceiling(math.distance(from, to)));
                for (int j = 0; j <= steps; j++)
                {
                    float2 point = math.lerp(from, to, (float)j / steps);
                    string conflict = OutwardSurveyConflict(Nearby(point), point, .5f, true);
                    if (conflict != null || WaterUtils.SampleDepth(ref water, new float3(point.x, 0, point.y)) >= .05f)
                    {
                        footprintConflict = true;
                        return $"The replacement fence reaches {conflict ?? "water"}.";
                    }
                }
            }
            if (importedUnits.HasValue && finish.Surface.Length > 0)
            {
                var ring = new float2[finish.Surface.Length];
                if (ring.Length < 3) return "The mixed grade is missing its measured shoulder surface.";
                float2 low = finish.Surface[0], high = low;
                for (int i = 0; i < ring.Length; i++)
                {
                    ring[i] = finish.Surface[i];
                    low = math.min(low, ring[i]);
                    high = math.max(high, ring[i]);
                }
                int2 size = (int2)math.ceil((high - low) / 2f);
                // Check actual scanline spans at full resolution. The undo patch limit
                // is not a limit on how many 2 m surface probes a shoulder can contain.
                const int maximumSamples = GradeSampleLimit;
                if (math.any(size <= 0) || math.any(size > maximumSamples))
                    return "The measured shoulder has invalid dimensions.";
                int samples = 0;
                var crossings = new List<float>(ring.Length);
                for (int row = 0; row < size.y; row++)
                {
                    float z = low.y + 2 * row + 1;
                    crossings.Clear();
                    for (int i = 0; i < ring.Length; i++)
                    {
                        float2 a = ring[i], b = ring[(i + 1) % ring.Length];
                        if ((a.y > z) == (b.y > z)) continue;
                        crossings.Add(math.lerp(a.x, b.x, (z - a.y) / (b.y - a.y)));
                    }
                    crossings.Sort();
                    for (int i = 0; i + 1 < crossings.Count; i += 2)
                    {
                        int start = math.max(0, (int)math.ceil((crossings[i] - low.x - 1) / 2f));
                        int end = math.min(size.x, (int)math.ceil((crossings[i + 1] - low.x - 1) / 2f));
                        if (samples + (end - start) > maximumSamples)
                            return $"The graded shoulder needs more than {maximumSamples:N0} checks inside its footprint at 2 m spacing. Fit a shorter subsection.";
                        for (int x = start; x < end; x++)
                        {
                            samples++;
                            var point = new float2(low.x + 2 * x + 1, z);
                            string conflict = OutwardSurveyConflict(Nearby(point), point, 1.42f, true);
                            if (conflict == null && WaterUtils.SampleDepth(ref water, new float3(point.x, 0, point.y)) < .05f) continue;
                            footprintConflict = true;
                            return $"The shoulder surface reaches {conflict ?? "water"}.";
                        }
                    }
                }
            }
            return "";
        }

        private static string OutwardSurveyConflict(System.Collections.Generic.List<PlatFeature> features, float2 point, float clearance, bool surfaceOnly=false, bool reviewSurfaces=true, bool bankCut=false)
        {
            foreach (var feature in features)
                if (feature.Clearance != PlatClearance.SelectedPerimeter &&
                    (!reviewSurfaces || feature.Clearance != PlatClearance.StandaloneSurface) &&
                    PlatReceiverIntersects(feature, point, clearance + ((surfaceOnly || bankCut) && feature.Kind==PlatKind.LandfillBuilding && feature.Polygon!=null && feature.Polygon.Length>=3 ? (surfaceOnly ? 0f : 1f) : math.max(4f, feature.TerrainBlendWidth))))
                    return string.IsNullOrEmpty(feature.Name) ? feature.Kind.ToString() : feature.Name;
            return null;
        }
    }
}
