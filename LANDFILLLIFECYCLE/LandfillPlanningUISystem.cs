using System;
using Colossal.UI.Binding;
using Game.City;
using Game.Common;
using Game.Economy;
using Game.Prefabs;
using Game.Simulation;
using Unity.Collections;
using Unity.Entities;

namespace LANDFILLLIFECYCLE
{
    public partial class LandfillLifecycleUISystem
    {
        private CitySystem m_PlanningCity;
        private GarbageAccumulationSystem m_GarbageAccumulation;
        private PrefabSystem m_PlanningPrefabSystem;
        private EntityQuery m_LandfillPrefabs, m_StorageAreaPrefabs;
        private ValueBinding<string> m_PlanningSnapshot, m_PlanningReference;
        private int m_PlanningBaseCapacity, m_PlanningAreaCapacity, m_ReferenceRefresh;

        private void RegisterPlanningBindings()
        {
            m_PlanningCity = World.GetOrCreateSystemManaged<CitySystem>();
            m_GarbageAccumulation = World.GetOrCreateSystemManaged<GarbageAccumulationSystem>();
            m_PlanningPrefabSystem = World.GetOrCreateSystemManaged<PrefabSystem>();
            m_LandfillPrefabs = GetEntityQuery(ComponentType.ReadOnly<GarbageFacilityData>(),
                ComponentType.ReadOnly<BuildingData>(), ComponentType.ReadOnly<PrefabData>(),
                ComponentType.Exclude<Deleted>());
            m_StorageAreaPrefabs = GetEntityQuery(ComponentType.ReadOnly<StorageAreaData>(),
                ComponentType.ReadOnly<PrefabData>(), ComponentType.Exclude<Deleted>());
            AddBinding(m_PlanningSnapshot = new ValueBinding<string>(Group, "planningSnapshot", ""));
            AddBinding(m_PlanningReference = new ValueBinding<string>(Group, "planningReference", ""));
        }

        private void ResetPlanningReference()
        {
            m_PlanningBaseCapacity = m_PlanningAreaCapacity = m_ReferenceRefresh = 0;
            m_PlanningSnapshot.Update("");
            m_PlanningReference.Update("");
        }

        private int GarbageAreaCapacity(Entity area)
        {
            if (area == Entity.Null || !EntityManager.Exists(area) ||
                !EntityManager.HasComponent<StorageAreaData>(area)) return 0;
            StorageAreaData storage = EntityManager.GetComponentData<StorageAreaData>(area);
            return storage.m_Resources == Resource.Garbage ? Math.Max(storage.m_Capacity, 0) : 0;
        }

        private int LandfillAreaCapacity(Entity landfillPrefab)
        {
            if (!EntityManager.HasBuffer<SubArea>(landfillPrefab)) return 0;
            var areas = EntityManager.GetBuffer<SubArea>(landfillPrefab, true);
            int capacity = 0;
            foreach (var reference in areas)
            {
                int candidate = GarbageAreaCapacity(reference.m_Prefab);
                if (candidate == 0) continue;
                if (capacity != 0 && capacity != candidate) return 0;
                capacity = candidate;
            }
            return capacity;
        }

        private int CommonGarbageAreaCapacity()
        {
            using var areas = m_StorageAreaPrefabs.ToEntityArray(Allocator.Temp);
            int capacity = 0;
            foreach (Entity area in areas)
            {
                int candidate = GarbageAreaCapacity(area);
                if (candidate == 0) continue;
                if (capacity != 0 && capacity != candidate) return 0;
                capacity = candidate;
            }
            return capacity;
        }

        private void RefreshPlanningReference()
        {
            using var prefabs = m_LandfillPrefabs.ToEntityArray(Allocator.Temp);
            string name = "";
            int bestRank = int.MaxValue;
            int baseCapacity = 0, areaCapacity = 0;
            Entity referencePrefab = Entity.Null;
            foreach (Entity entity in prefabs)
            {
                var data = EntityManager.GetComponentData<GarbageFacilityData>(entity);
                if (!data.m_LongTermStorage || data.m_IndustrialWasteOnly ||
                    !m_PlanningPrefabSystem.TryGetPrefab(entity, out PrefabBase prefab)) continue;
                string candidate = prefab.name;
                if (string.IsNullOrEmpty(candidate)) continue;
                int capacity = LandfillAreaCapacity(entity);
                int rank = candidate.Equals("Landfill", StringComparison.OrdinalIgnoreCase) ||
                    candidate.Equals("Landfill Site", StringComparison.OrdinalIgnoreCase) ? 0 : capacity > 0 ? 1 : 2;
                if (rank > bestRank || (rank == bestRank && string.CompareOrdinal(candidate, name) >= 0)) continue;
                bestRank = rank;
                referencePrefab = entity;
                name = candidate;
                baseCapacity = Math.Max(0, data.m_GarbageCapacity);
                areaCapacity = capacity;
            }
            m_PlanningBaseCapacity = baseCapacity;
            if (referencePrefab != Entity.Null && areaCapacity == 0)
            {
                areaCapacity = m_Closure.FindPlacedAreaCapacity(referencePrefab);
                if (areaCapacity == 0) areaCapacity = CommonGarbageAreaCapacity();
            }
            m_PlanningAreaCapacity = areaCapacity;
            m_PlanningReference.Update(name);
        }

        private void PublishPlanning(long freeStorage)
        {
            if (--m_ReferenceRefresh <= 0)
            {
                RefreshPlanningReference();
                m_ReferenceRefresh = 10;
            }
            Entity city = m_PlanningCity.City;
            int population = city != Entity.Null && EntityManager.Exists(city) && EntityManager.HasComponent<Population>(city)
                ? EntityManager.GetComponentData<Population>(city).m_Population : -1;
            long wastePerDay = Math.Max(0, m_GarbageAccumulation.garbageAccumulation);
            // The garbage infoview reads the same rate. AreaUtils scales the area prefab's capacity by 1/64 per square metre.
            double density = m_PlanningAreaCapacity / 64.0;
            m_PlanningSnapshot.Update(FormattableString.Invariant(
                $"[{population},{wastePerDay},{m_PlanningBaseCapacity},{density},{freeStorage}]"));
        }
    }
}
