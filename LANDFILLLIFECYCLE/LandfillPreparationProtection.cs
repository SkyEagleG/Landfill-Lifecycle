using System;
using System.Collections.Generic;
using Colossal.Collections;
using Colossal.Mathematics;
using Game.Areas;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using ZoneBlock = Game.Zones.Block;
using ZoneCell = Game.Zones.Cell;
using ZoneUtils = Game.Zones.ZoneUtils;

namespace LANDFILLLIFECYCLE
{
    public sealed partial class LandfillPreparationSystem
    {
        private const int PreparationHitLimit = 24000;

        private List<Bounds2> ReadPreparationProtection(Bounds2 survey, Entity selectedArea)
        {
            var objects = World.GetOrCreateSystemManaged<Game.Objects.SearchSystem>().GetStaticSearchTree(true, out var objectReady);
            var networkSystem = World.GetOrCreateSystemManaged<Game.Net.SearchSystem>();
            var networks = networkSystem.GetNetSearchTree(true, out var netReady);
            var lanes = networkSystem.GetLaneSearchTree(true, out var laneReady);
            var areas = World.GetOrCreateSystemManaged<Game.Areas.SearchSystem>().GetSearchTree(true, out var areaReady);
            var zones = World.GetOrCreateSystemManaged<Game.Zones.SearchSystem>().GetSearchTree(true, out var zoneReady);
            JobHandle.CombineDependencies(objectReady, netReady, laneReady).Complete();
            areaReady.Complete();
            zoneReady.Complete();
            var result = new List<Bounds2>();
            using var hits = new NativeList<PreparationHit<Entity>>(Allocator.Temp);
            var iterator = new PreparationNearby<Entity> { Survey = survey, Hits = hits };
            objects.Iterate(ref iterator);
            CheckPreparationHitCount(hits.Length);
            foreach (var hit in hits)
            {
                Entity entity = hit.Item;
                if (!PreparationLive(entity)) continue;
                var bounds = hit.Bounds;
                if (EntityManager.HasComponent<Game.Buildings.Lot>(entity))
                {
                    Entity prefab = EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab;
                    float2 center = EntityManager.GetComponentData<Game.Objects.Transform>(entity).m_Position.xz;
                    float reach = 12f;
                    if (EntityManager.HasComponent<BuildingData>(prefab))
                        reach += math.length((float2)EntityManager.GetComponentData<BuildingData>(prefab).m_LotSize * 4f);
                    if (EntityManager.HasComponent<BuildingTerraformData>(prefab))
                        reach += math.cmax(math.abs(EntityManager.GetComponentData<BuildingTerraformData>(prefab).m_Smooth));
                    if (EntityManager.HasBuffer<AdditionalBuildingTerraformElement>(prefab))
                        foreach (var foundation in EntityManager.GetBuffer<AdditionalBuildingTerraformElement>(prefab, true))
                            reach = math.max(reach, 12f + math.length(math.max(math.abs(foundation.m_Area.min), math.abs(foundation.m_Area.max))));
                    bounds = new Bounds2(math.min(bounds.min, center - reach), math.max(bounds.max, center + reach));
                }
                result.Add(ExpandPreparationBounds(bounds, 2f));
            }

            hits.Clear();
            networks.Iterate(ref iterator);
            CheckPreparationHitCount(hits.Length);
            foreach (var hit in hits)
            {
                if (!PreparationLive(hit.Item)) continue;
                float padding = 8f;
                if (EntityManager.HasComponent<PrefabRef>(hit.Item))
                {
                    Entity prefab = EntityManager.GetComponentData<PrefabRef>(hit.Item).m_Prefab;
                    if (EntityManager.HasComponent<NetData>(prefab))
                        padding = math.max(padding, NetUtils.GetTerrainSmoothingWidth(EntityManager.GetComponentData<NetData>(prefab)));
                }
                result.Add(ExpandPreparationBounds(hit.Bounds, padding));
            }

            hits.Clear();
            lanes.Iterate(ref iterator);
            CheckPreparationHitCount(hits.Length);
            foreach (var hit in hits)
                if (PreparationLive(hit.Item)) result.Add(ExpandPreparationBounds(hit.Bounds, 1f));

            using var parcels = new NativeList<PreparationHit<AreaSearchItem>>(Allocator.Temp);
            var areaIterator = new PreparationNearby<AreaSearchItem> { Survey = survey, Hits = parcels };
            areas.Iterate(ref areaIterator);
            CheckPreparationHitCount(parcels.Length);
            bool allowUnpurchased = World.GetOrCreateSystemManaged<Game.City.CityConfigurationSystem>().unlockMapTiles;
            foreach (var hit in parcels)
            {
                Entity entity = hit.Item.m_Area;
                if (entity == selectedArea || !PreparationLive(entity)) continue;
                if (!allowUnpurchased && EntityManager.HasComponent<Game.Areas.MapTile>(entity) && EntityManager.HasComponent<Native>(entity))
                    result.Add(hit.Bounds);
                if (EntityManager.HasComponent<Game.Areas.Lot>(entity) || EntityManager.HasComponent<Storage>(entity) ||
                    EntityManager.HasComponent<Game.Areas.Terrain>(entity) || EntityManager.HasComponent<Game.Areas.Surface>(entity) ||
                    EntityManager.HasComponent<Game.Areas.Space>(entity) || EntityManager.HasComponent<Clip>(entity))
                    result.Add(ExpandPreparationBounds(hit.Bounds, 4f));
            }

            hits.Clear();
            zones.Iterate(ref iterator);
            CheckPreparationHitCount(hits.Length);
            int zonedCount = 0;
            foreach (var hit in hits)
            {
                if (!PreparationLive(hit.Item)) continue;
                if (!EntityManager.HasComponent<ZoneBlock>(hit.Item) || !EntityManager.HasBuffer<ZoneCell>(hit.Item))
                    throw new InvalidOperationException("A nearby zone block could not be read.");
                var block = EntityManager.GetComponentData<ZoneBlock>(hit.Item);
                var cells = EntityManager.GetBuffer<ZoneCell>(hit.Item, true);
                if (block.m_Size.x <= 0 || block.m_Size.y <= 0 || (long)block.m_Size.x * block.m_Size.y > cells.Length)
                    throw new InvalidOperationException("A nearby zone block has an incomplete cell grid.");
                float2 extent = 4f * (math.abs(block.m_Direction) + math.abs(MathUtils.Right(block.m_Direction)));
                for (int index = 0; index < cells.Length; index++)
                {
                    if (cells[index].m_Zone.Equals(Game.Zones.ZoneType.None)) continue;
                    var coordinate = new int2(index % block.m_Size.x, index / block.m_Size.x);
                    float2 center = ZoneUtils.GetCellPosition(block, coordinate).xz;
                    var bounds = new Bounds2(center - extent, center + extent);
                    if (!MathUtils.Intersect(survey, bounds)) continue;
                    CheckPreparationHitCount(++zonedCount);
                    result.Add(bounds);
                }
            }
            return result;
        }

        private bool PreparationLive(Entity entity) =>
            EntityManager.Exists(entity) && !EntityManager.HasComponent<Deleted>(entity) && !EntityManager.HasComponent<Temp>(entity);

        private static Bounds2 ExpandPreparationBounds(Bounds2 bounds, float margin) =>
            new Bounds2(bounds.min - margin, bounds.max + margin);

        private static void CheckPreparationHitCount(int count)
        {
            if (count >= PreparationHitLimit) throw new InvalidOperationException("The infrastructure survey exceeds its hit limit.");
        }

        private struct PreparationHit<T> where T : unmanaged
        {
            public T Item;
            public Bounds2 Bounds;
        }

        private struct PreparationNearby<T> : INativeQuadTreeIterator<T, QuadTreeBoundsXZ>, INativeQuadTreeIterator<T, Bounds2>
            where T : unmanaged, IEquatable<T>
        {
            public Bounds2 Survey;
            public NativeList<PreparationHit<T>> Hits;
            public int Limit;
            public bool Intersect(QuadTreeBoundsXZ bounds) => Intersect(bounds.m_Bounds.xz);
            public bool Intersect(Bounds2 bounds) => Hits.Length < (Limit > 0 ? Limit : PreparationHitLimit) && MathUtils.Intersect(bounds, Survey);
            public void Iterate(QuadTreeBoundsXZ bounds, T item) => Iterate(bounds.m_Bounds.xz, item);

            public void Iterate(Bounds2 bounds, T item)
            {
                if (Intersect(bounds)) Hits.Add(new PreparationHit<T> { Item = item, Bounds = bounds });
            }
        }
    }
}
