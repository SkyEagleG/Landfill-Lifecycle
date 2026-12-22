using System;
using System.Collections.Generic;
using System.Linq;
using Colossal.Serialization.Entities;
using Game.Common;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    public struct LandfillConversionSoilApplied : IComponentData, ISerializable
    {
        internal double Volume;
        public void Serialize<T>(T writer) where T : IWriter => writer.Write(Volume);
        public void Deserialize<T>(T reader) where T : IReader => reader.Read(out Volume);
    }

    public struct LandfillCapDepthState : IComponentData, ISerializable
    {
        internal bool Staged;
        internal int Layers;
        public void Serialize<T>(T writer) where T : IWriter { writer.Write(Staged); writer.Write(Layers); }
        public void Deserialize<T>(T reader) where T : IReader { reader.Read(out Staged); reader.Read(out Layers); }
    }

    [InternalBufferCapacity(0)]
    public struct LandfillCapDepthSample : IBufferElementData, ISerializable
    {
        internal LandfillOutwardGradeCell Baseline;
        public void Serialize<T>(T writer) where T : IWriter => Baseline.Serialize(writer);
        public void Deserialize<T>(T reader) where T : IReader => Baseline.Deserialize(reader);
    }

    public partial class LandfillSurfacePrototype
    {
        private bool m_CapDepthRequested;
        private Entity m_SoilQuoteSite;
        private LandfillOutwardGradeCell[] m_SoilQuoteChanges;
        private double m_SoilQuoteVolume;
        private List<IReadOnlyList<float2>> SoilRings(Entity facility)
        {
            var rings = new List<IReadOnlyList<float2>> { Ring(Source(facility)).ConvertAll(point => point.xz) };
            if (!EM.HasComponent<LandfillPreparationDraft>(facility) || !EM.HasBuffer<LandfillPreparationOutline>(facility))
                return rings;
            var outlineBuffer = EM.GetBuffer<LandfillPreparationOutline>(facility, true);
            var outline = new float2[outlineBuffer.Length];
            for (int i = 0; i < outline.Length; i++) outline[i] = outlineBuffer[i].Position.xz;
            var draft = EM.GetComponentData<LandfillPreparationDraft>(facility);
            using var query = EM.CreateEntityQuery(ComponentType.ReadOnly<LandfillExteriorCover>(), ComponentType.ReadOnly<PrefabRef>(),
                ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            using var surfaces = query.ToEntityArray(Allocator.Temp);
            foreach (Entity surface in surfaces)
            {
                var record = EM.GetComponentData<LandfillExteriorCover>(surface);
                if (record.Facility == facility && ApprovedExteriorCover(surface, record, draft, outline))
                    rings.Add(Ring(surface).ConvertAll(point => point.xz));
            }
            return rings;
        }

        private void ApplySoilPatches(LandfillOutwardTerrainPatch[] patches)
        {
            if (patches.Length == 0) return;
            var water = World.GetExistingSystemManaged<WaterSystem>();
            Require(water != null, "The terrain water system is unavailable");
            int written = 0;
            try
            {
                for (; written < patches.Length; written++)
                    UnityEngine.Object.Destroy(patches[written].Write(m_Terrain, water, graded: true));
            }
            catch
            {
                for (int i = Math.Min(written, patches.Length - 1); i >= 0; i--)
                    UnityEngine.Object.Destroy(patches[i].Write(m_Terrain, water, graded: false));
                throw;
            }
        }

        private void CaptureCapDepthIfEnabled(Entity facility, bool staged)
        {
            if (EM.HasComponent<LandfillCapDepthState>(facility)) return;
            var terrain = m_Terrain.GetHeightData(waitForPending: true);
            var baseline = LandfillCappingTerrainDepth.Capture(m_Terrain, terrain, SoilRings(facility));
            var samples = EM.AddBuffer<LandfillCapDepthSample>(facility);
            samples.EnsureCapacity(baseline.Length);
            foreach (var sample in baseline) samples.Add(new LandfillCapDepthSample { Baseline = sample });
            EM.AddComponentData(facility, new LandfillCapDepthState { Staged = staged });
        }

        private void SetCapDepth(Entity facility, int layers)
        {
            if (!EM.HasComponent<LandfillCapDepthState>(facility)) return;
            var state = EM.GetComponentData<LandfillCapDepthState>(facility);
            if (state.Layers == layers) return;
            Require(EM.HasBuffer<LandfillCapDepthSample>(facility), "The recorded cap terrain baseline is missing");
            var buffer = EM.GetBuffer<LandfillCapDepthSample>(facility, true);
            var baseline = new LandfillOutwardGradeCell[buffer.Length];
            for (int i = 0; i < baseline.Length; i++) baseline[i] = buffer[i].Baseline;
            var terrain = m_Terrain.GetHeightData(waitForPending: true);
            ApplySoilPatches(LandfillCappingTerrainDepth.PrepareStage(m_Terrain, terrain, baseline, state.Staged,
                state.Layers, layers, out double volume, LegacyCap));
            state.Layers = layers;
            EM.SetComponentData(facility, state);
            Mod.log.Info($"CAPPING TERRAIN DEPTH facility={facility} layers={layers} depth={LandfillCappingTerrainDepth.Depth(state.Staged, layers, LegacyCap):F3} volume={volume:F2}");
        }

        private void RemoveCapDepth(Entity facility)
        {
            SetCapDepth(facility, 0);
            if (EM.HasComponent<LandfillCapDepthState>(facility)) EM.RemoveComponent<LandfillCapDepthState>(facility);
            if (EM.HasBuffer<LandfillCapDepthSample>(facility)) EM.RemoveComponent<LandfillCapDepthSample>(facility);
        }

        internal string ConversionSoil(Entity facility, int choice)
        {
            if (EM.HasComponent<LandfillConversionSoilApplied>(facility))
                return "Conversion soil has already been placed above this cap.";
            if (!HasCappingPlan(facility) || Busy || !IsToolQueueClear(facility))
                return "Select a verified capped landfill and finish any active terrain or surface tools.";
            try
            {
                if (choice == 0)
                {
                    if (m_SoilQuoteSite != facility || m_SoilQuoteChanges == null)
                        return "Calculate a soil plan for this landfill first.";
                    var terrain = m_Terrain.GetHeightData(waitForPending: true);
                    ApplySoilPatches(LandfillCappingTerrainDepth.PreparePatches(m_Terrain, terrain, m_SoilQuoteChanges));
                    EM.AddComponentData(facility, new LandfillConversionSoilApplied { Volume = m_SoilQuoteVolume });
                    Mod.log.Info($"CONVERSION SOIL facility={facility} cells={m_SoilQuoteChanges.Length} volume={m_SoilQuoteVolume:F2}");
                    m_SoilQuoteChanges = null;
                    return $"Placed {m_SoilQuoteVolume:N1} m³ of soil above the cap.";
                }
                m_SoilQuoteSite = Entity.Null;
                m_SoilQuoteChanges = null;
                if (choice < 1 || choice > 3) return "Choose a conversion soil treatment.";
                var grid = m_Terrain.GetHeightData(waitForPending: true);
                var rings = SoilRings(facility);
                var baseline = LandfillCappingTerrainDepth.Capture(m_Terrain, grid, rings);
                const float blend = 6;
                const float halfPad = 6;
                const double maxRaise = 2;
                var zones = new List<LandfillConversionSoilPlan.Zone>();
                if (choice < 3)
                {
                    foreach (var ring in rings)
                    {
                        double target = 0;
                        if (choice == 2)
                        {
                            var heights = baseline.Where(sample => LandfillOutwardCornerGrade.InsideRing(ring, Point(sample.Pixel, grid)))
                                .Select(sample => sample.RawBefore).OrderBy(value => value).ToArray();
                            if (heights.Length == 0) continue;
                            target = heights[heights.Length / 4] / (double)grid.scale.y - grid.offset.y;
                        }
                        zones.Add(new LandfillConversionSoilPlan.Zone(choice == 1 ? LandfillConversionSoilPlan.Purpose.Smooth :
                            LandfillConversionSoilPlan.Purpose.FillGap, ring, target, blend));
                    }
                }
                else
                {
                    var ring = rings[0];
                    float2 center = ring.Aggregate(new float2(0), (sum, point) => sum + point) / ring.Count;
                    var points = baseline.Select(sample => (Point: Point(sample.Pixel, grid), sample.RawBefore)).ToArray();
                    float outer = halfPad + blend;
                    bool found = false;
                    foreach (var candidate in points.OrderBy(sample => math.distancesq(center, sample.Point)))
                    {
                        float2 p = candidate.Point;
                        if (!LandfillOutwardCornerGrade.InsideRing(ring, p) ||
                            LandfillConversionSoilPlan.DistanceToBoundary(ring, p) < outer * math.sqrt(2)) continue;
                        var pad = points.Where(sample => math.all(math.abs(sample.Point - p) <= halfPad)).ToArray();
                        if (pad.Length < 4) continue;
                        ushort top = pad.Max(sample => sample.RawBefore);
                        if (top - pad.Min(sample => sample.RawBefore) > maxRaise * grid.scale.y) continue;
                        var footprint = new[] { p + new float2(-outer, -outer), p + new float2(outer, -outer),
                            p + new float2(outer, outer), p + new float2(-outer, outer) };
                        zones.Add(new LandfillConversionSoilPlan.Zone(LandfillConversionSoilPlan.Purpose.LevelPad, footprint,
                            top / (double)grid.scale.y - grid.offset.y, blend));
                        found = true;
                        break;
                    }
                    if (!found) return "A 12 m level pad plus its transitions cannot fit within the two-metre fill limit.";
                }
                m_SoilQuoteChanges = LandfillConversionSoilPlan.Plan(grid, baseline, zones, maxRaise, out m_SoilQuoteVolume);
                if (m_SoilQuoteChanges.Length == 0)
                {
                    m_SoilQuoteChanges = null;
                    return "This treatment needs no soil at the sampled locations.";
                }
                m_SoilQuoteSite = facility;
                return $"Soil plan calculated. Confirm to place {m_SoilQuoteVolume:N1} m³ above the cap.";
            }
            catch (InvalidOperationException error)
            {
                m_SoilQuoteChanges = null;
                return error.Message;
            }

            static float2 Point(int2 pixel, TerrainHeightData terrain) => (float2)pixel / terrain.scale.xz - terrain.offset.xz;
        }
    }
}
