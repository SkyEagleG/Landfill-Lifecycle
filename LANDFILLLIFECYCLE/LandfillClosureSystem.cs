using Game;
using System.Collections.Generic;
using Game.Buildings;
using Game.Common;
using Game.Economy;
using Game.Prefabs;
using Game.Tools;
using Unity.Collections;
using System.Text;
using Unity.Entities;

namespace LANDFILLLIFECYCLE
{
    internal enum LandfillDisplayStage { Operating, PreCapping, Capping, Closed, PreConversion, Converting, Converted }
    [System.Flags]
    internal enum LandfillInactiveReason { None = 0, SwitchedOff = 1, MissingRoad = 2 }

    /// <summary>
    /// V5.7 closure guard prototype. Clears vanilla Empty option for capping/closed landfills.
    /// Explicit phase changes are applied by the UI system.
    /// </summary>
    public partial class LandfillClosureSystem : GameSystemBase
    {
        private EntityQuery m_Facilities;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Facilities = GetEntityQuery(
                ComponentType.ReadOnly<Building>(),
                ComponentType.ReadOnly<Game.Buildings.GarbageFacility>(),
                ComponentType.ReadOnly<PrefabRef>(),
                ComponentType.Exclude<Deleted>());
            Mod.log.Info("Closure guard initialized (Empty option guard; no visual or park changes).");
        }

        public bool IsLandfill(Entity entity)
        {
            if (entity == Entity.Null || !EntityManager.Exists(entity) ||
                EntityManager.HasComponent<Deleted>(entity) ||
                EntityManager.HasComponent<Temp>(entity) ||
                !EntityManager.HasComponent<Building>(entity) ||
                !EntityManager.HasComponent<Game.Buildings.GarbageFacility>(entity) ||
                !EntityManager.HasComponent<PrefabRef>(entity)) return false;

            PrefabRef prefab = EntityManager.GetComponentData<PrefabRef>(entity);
            return EntityManager.Exists(prefab.m_Prefab) &&
                EntityManager.HasComponent<GarbageFacilityData>(prefab.m_Prefab) &&
                EntityManager.GetComponentData<GarbageFacilityData>(prefab.m_Prefab).m_LongTermStorage;
        }

        internal bool TryReadStorage(Entity entity, out long waste, out long capacity)
        {
            waste = capacity = 0;
            if (!IsLandfill(entity)) return false;

            // GarbageFacilityAISystem totals building resources and every storage SubArea.
            // Transfers between those stores leave the total unchanged.
            Entity prefab = EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab;
            var data = EntityManager.GetComponentData<GarbageFacilityData>(prefab);
            if (EntityManager.HasBuffer<InstalledUpgrade>(entity))
                UpgradeUtils.CombineStats(EntityManager, ref data, EntityManager.GetBuffer<InstalledUpgrade>(entity, true));
            capacity = data.m_GarbageCapacity;
            if (EntityManager.HasBuffer<Resources>(entity))
                waste = EconomyUtils.GetResources(Resource.Garbage, EntityManager.GetBuffer<Resources>(entity, true));

            if (EntityManager.HasBuffer<Game.Areas.SubArea>(entity))
            {
                var areas = EntityManager.GetBuffer<Game.Areas.SubArea>(entity, true);
                foreach (var reference in areas)
                {
                    Entity area = reference.m_Area;
                    if (!EntityManager.Exists(area) || EntityManager.HasComponent<Deleted>(area) ||
                        EntityManager.HasComponent<Temp>(area)) return false;
                    if (!EntityManager.HasComponent<Game.Areas.Storage>(area)) continue;
                    if (!EntityManager.HasComponent<Game.Areas.Geometry>(area) ||
                        !EntityManager.HasComponent<PrefabRef>(area)) return false;
                    Entity areaPrefab = EntityManager.GetComponentData<PrefabRef>(area).m_Prefab;
                    if (!EntityManager.Exists(areaPrefab) || !EntityManager.HasComponent<StorageAreaData>(areaPrefab))
                        return false;
                    var geometry = EntityManager.GetComponentData<Game.Areas.Geometry>(area);
                    var storageData = EntityManager.GetComponentData<StorageAreaData>(areaPrefab);
                    int areaCapacity = Game.Areas.AreaUtils.CalculateStorageCapacity(geometry, storageData);
                    if (areaCapacity <= 0) return false;
                    capacity += areaCapacity;
                    waste += EntityManager.GetComponentData<Game.Areas.Storage>(area).m_Amount;
                }
            }
            return capacity > 0;
        }

        public LandfillLifecyclePhase GetPhase(Entity entity)
        {
            if (!IsLandfill(entity) || !EntityManager.HasComponent<LandfillClosureState>(entity))
                return LandfillLifecyclePhase.Operating;
            return EntityManager.GetComponentData<LandfillClosureState>(entity).m_Phase;
        }

        internal LandfillDisplayStage GetDisplayStage(Entity entity, out int template)
        {
            template = 0;
            var phase = GetPhase(entity);
            if (phase == LandfillLifecyclePhase.Capping)
                return World.GetExistingSystemManaged<LandfillSurfacePrototype>()?.IsPreCapping(entity) == true
                    ? LandfillDisplayStage.PreCapping : LandfillDisplayStage.Capping;
            if (phase != LandfillLifecyclePhase.Closed) return LandfillDisplayStage.Operating;
            if (!EntityManager.HasComponent<LandfillConversionWork>(entity)) return LandfillDisplayStage.Closed;
            var work = EntityManager.GetComponentData<LandfillConversionWork>(entity);
            if (work.Step == ConversionStep.WaitingForMaterials) return LandfillDisplayStage.PreConversion;
            if (work.Step != ConversionStep.Converted) return LandfillDisplayStage.Converting;
            if (EntityManager.HasComponent<LandfillConversionState>(entity))
                template = EntityManager.GetComponentData<LandfillConversionState>(entity).Selected;
            return LandfillDisplayStage.Converted;
        }

        internal LandfillInactiveReason GetInactiveReason(Entity entity)
        {
            var building = EntityManager.GetComponentData<Building>(entity);
            var reason = BuildingUtils.CheckOption(building, BuildingOption.Inactive)
                ? LandfillInactiveReason.SwitchedOff : LandfillInactiveReason.None;
            Entity prefab = EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab;
            if (!EntityManager.HasComponent<BuildingData>(prefab)) return reason;
            var flags = EntityManager.GetComponentData<BuildingData>(prefab).m_Flags;
            const Game.Prefabs.BuildingFlags roadFlags =
                Game.Prefabs.BuildingFlags.RequireRoad | Game.Prefabs.BuildingFlags.NoRoadConnection;
            if ((flags & roadFlags) != Game.Prefabs.BuildingFlags.RequireRoad) return reason;
            Entity road = building.m_RoadEdge;
            if (road == Entity.Null || !EntityManager.Exists(road) || EntityManager.HasComponent<Deleted>(road) ||
                EntityManager.HasComponent<Temp>(road))
                reason |= LandfillInactiveReason.MissingRoad;
            return reason;
        }

        internal (int[] stages, int total, int meadow, int solar, int reserve, int inactive, int full, int preGrade, long free) GetOverview(HashSet<Entity> fullSites, HashSet<Entity> issues)
        {
            var surface = World.GetExistingSystemManaged<LandfillSurfacePrototype>();
            var construction = World.GetExistingSystemManaged<LandfillPlayerOutwardConstruction>();
            issues.Clear();
            var stages = new int[(int)LandfillDisplayStage.Converted + 1];
            int total = 0, meadow = 0, solar = 0, reserve = 0, inactive = 0, full = 0, preGrade = 0;
            long free = 0;
            using (NativeArray<Entity> entities = m_Facilities.ToEntityArray(Allocator.Temp))
            {
                for (int i = 0; i < entities.Length; i++)
                {
                    Entity entity = entities[i];
                    if (!IsLandfill(entity)) continue;
                    total++;
                    LandfillDisplayStage stage = GetDisplayStage(entity, out int template);
                    bool blocked = surface?.CanRetryCapping(entity) == true || construction?.CanRetryRollback(entity) == true ||
                        (stage==LandfillDisplayStage.Capping && surface?.CanRetrySavedCover(entity)==true);
                    if (blocked) issues.Add(entity);
                    bool holding = !blocked && stage == LandfillDisplayStage.Operating && PreGradeHolding(EntityManager, entity);
                    if (holding) preGrade++;
                    // Only the overview changes. The landfill remains closed for simulation.
                    if (!blocked && stage == LandfillDisplayStage.Closed && EntityManager.HasComponent<LandfillParks514.ParkLedger>(entity))
                    {
                        var ledger = EntityManager.GetComponentData<LandfillParks514.ParkLedger>(entity);
                        if (ledger.Version == LandfillParks514.ParkSafety.Schema && ledger.Phase == LandfillParks514.ParkSafety.Built && (ledger.Kind == 0 || ledger.Kind == 1))
                        {
                            stages[(int)LandfillDisplayStage.Converted]++;
                            if (ledger.Kind == 0) meadow++;
                            else reserve++;
                            if (GetInactiveReason(entity) != LandfillInactiveReason.None) inactive++;
                            continue;
                        }
                    }
                    if (!blocked && !holding) stages[(int)stage]++;
                    var reason = GetInactiveReason(entity);
                    if (reason != LandfillInactiveReason.None) inactive++;
                    if (!blocked && !holding && stage == LandfillDisplayStage.Operating && TryReadStorage(entity, out long waste, out long capacity))
                    {
                        if (waste >= capacity)
                        {
                            full++;
                            fullSites.Add(entity);
                        }
                        else if (reason == LandfillInactiveReason.None)
                            free += capacity - waste;
                    }
                    if (stage == LandfillDisplayStage.Converted)
                    {
                        if (template == LandfillConversionState.Meadow) meadow++;
                        if (template == LandfillConversionState.Solar) solar++;
                    }
                }
            }
            return (stages, total, meadow, solar, reserve, inactive, full, preGrade, free);
        }

        internal int FindPlacedAreaCapacity(Entity prefab)
        {
            var surface = World.GetExistingSystemManaged<LandfillSurfacePrototype>();
            if (surface == null) return 0;
            using var entities = m_Facilities.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in entities)
            {
                if (EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab != prefab) continue;
                int capacity = surface.ReadGarbageAreaCapacity(entity);
                if (capacity > 0) return capacity;
            }
            return 0;
        }

        // Lightweight UI registry. IDs are entity indices for debugging, not permanent names.
        // Only the first 24 landfills are listed; summary counts cover the entire city.
        public string GetRegistryJson(HashSet<Entity> issues = null)
        {
            StringBuilder json = new StringBuilder("[");
            int added = 0;
            using (NativeArray<Entity> entities = m_Facilities.ToEntityArray(Allocator.Temp))
            {
                for (int i = 0; i < entities.Length && added < 24; i++)
                {
                    Entity entity = entities[i];
                    if (!IsLandfill(entity)) continue;
                    if (added++ > 0) json.Append(',');
                    LandfillDisplayStage stage = GetDisplayStage(entity, out int template);
                    long waste = 0, capacity = 0;
                    bool blocked = issues?.Contains(entity) == true;
                    bool holding = !blocked && stage == LandfillDisplayStage.Operating && PreGradeHolding(EntityManager, entity);
                    bool hasStorage = !holding && stage == LandfillDisplayStage.Operating && TryReadStorage(entity, out waste, out capacity);
                    json.Append("{\"id\":").Append(entity.Index)
                        .Append(",\"version\":").Append(entity.Version)
                        .Append(",\"phase\":\"").Append(blocked ? "EngineeringIssues" : stage.ToString())
                        .Append("\",\"template\":").Append(template)
                        .Append(",\"inactive\":").Append((int)GetInactiveReason(entity))
                        .Append(",\"preGrade\":").Append(holding ? "true" : "false")
                        .Append(",\"full\":").Append(!hasStorage ? "null" : waste >= capacity ? "true" : "false")
                        .Append('}');
                }
            }
            return json.Append(']').ToString();
        }


        // The supplied BuildingUtils.CheckOption implementation uses this same bit mask.
        // Clear the vanilla Empty option for any landfill already capping or closed.
        // Do NOT force IsFull: vanilla calculates it from actual storage and geometry.
        private void ClearEmptyOption(Entity entity)
        {
            if (!IsLandfill(entity)) return;
            Building building = EntityManager.GetComponentData<Building>(entity);
            uint emptyBit = 1u << (int)BuildingOption.Empty;
            if ((building.m_OptionMask & emptyBit) == 0u) return;
            building.m_OptionMask &= ~emptyBit;
            EntityManager.SetComponentData(entity, building);
            Mod.log.Info($"Cleared Empty option for landfill {entity.Index}.");
        }

        private void GuardClosedLandfills()
        {
            using (NativeArray<Entity> entities = m_Facilities.ToEntityArray(Allocator.Temp))
            {
                for (int i = 0; i < entities.Length; i++)
                {
                    Entity entity = entities[i];
                    if (!IsLandfill(entity) ||
                        !EntityManager.HasComponent<LandfillClosureState>(entity)) continue;
                    LandfillLifecyclePhase phase =
                        EntityManager.GetComponentData<LandfillClosureState>(entity).m_Phase;
                    if (phase == LandfillLifecyclePhase.Capping ||
                        phase == LandfillLifecyclePhase.Closed)
                        ClearEmptyOption(entity);
                }
            }
        }

        protected override void OnUpdate()
        {
            GuardClosedLandfills();
        }

        internal string SetPhase(Entity entity, LandfillLifecyclePhase target) =>
            SetPhase(entity, target, out _);

        internal string SetPhase(Entity entity, LandfillLifecyclePhase target, out bool changed)
        {
            changed = false;
            if (!IsLandfill(entity))
                return "Select a landfill to change its lifecycle state.";

            LandfillLifecyclePhase current = GetPhase(entity);

            if (target == LandfillLifecyclePhase.Operating)
            {
                if (current == LandfillLifecyclePhase.Closed)
                    return "Closed landfills cannot be reset.";
                if (Mod.CurrentSettings == null || !Mod.CurrentSettings.EnableDevelopmentStateReset)
                    return "Development reset is disabled in settings.";
                if (EntityManager.HasComponent<LandfillClosureState>(entity))
                    EntityManager.RemoveComponent<LandfillClosureState>(entity);
                if (EntityManager.HasComponent<LandfillWastePropSuppression>(entity))
                    EntityManager.RemoveComponent<LandfillWastePropSuppression>(entity);
                ClearCappingPropChoices(entity);
                changed = true;
                return "Landfill reset to Operating.";
            }

            if (target == LandfillLifecyclePhase.Capping)
            {
                if (current != LandfillLifecyclePhase.Operating)
                    return "Begin capping requires an Operating landfill.";
                if (!TryReadStorage(entity, out long waste, out long capacity))
                    return "Live landfill storage is unavailable.";
                Mod.log.Info($"CAPPING STORAGE facility={entity} waste={waste} capacity={capacity}");
                if (waste < capacity)
                {
#if LANDFILL_PREPARATION_TRIAL
                    // The recorded Corner 4 raster was surveyed at partial fill. Preserve its exact storage in this disposable handoff check.
                    if (World.GetExistingSystemManaged<LandfillPreparationTrial>()?.AllowsDisposableCornerCap(entity) != true)
                        return "The landfill is not full.";
#else
                    return "The landfill is not full.";
#endif
                }
            }

            if (target == LandfillLifecyclePhase.Closed && current != LandfillLifecyclePhase.Capping)
                return "The landfill must be in Capping before it can be marked Closed.";

            if (World.GetExistingSystemManaged<LandfillProcessingPrototype>()?.QueryReady() != true)
                return "The processing test could not verify the vanilla facility query. The landfill phase was not changed.";
            if (World.GetExistingSystemManaged<LandfillTransferProtection>()?.QueryReady() != true)
                return "The transfer test could not verify the vanilla dispatcher query. The landfill phase was not changed.";

            LandfillClosureState state = new LandfillClosureState
            {
                m_Version = 1,
                m_Phase = target
            };
            if (EntityManager.HasComponent<LandfillClosureState>(entity))
                EntityManager.SetComponentData(entity, state);
            else
                EntityManager.AddComponentData(entity, state);

            ClearEmptyOption(entity);
            changed = true;
            return $"Landfill changed from {current} to {target}.";
        }

        internal bool IsConversionRunning(Entity entity) =>
            (EntityManager.HasComponent<LandfillConversionWork>(entity) &&
                EntityManager.GetComponentData<LandfillConversionWork>(entity).Step != ConversionStep.Converted) ||
            (EntityManager.HasComponent<LandfillConversionTransition>(entity) &&
                EntityManager.GetComponentData<LandfillConversionTransition>(entity).Active);

        internal bool TryResetCoverPhase(Entity entity, bool allowClosed, bool forRegrade = false)
        {
            if (!IsLandfill(entity) || !EntityManager.HasComponent<LandfillCappingPlan>(entity) ||
                IsConversionRunning(entity) ||
                (allowClosed && !forRegrade && Mod.CurrentSettings?.EnableDevelopmentStateReset != true))
                return false;
            if (!allowClosed && GetPhase(entity) != LandfillLifecyclePhase.Capping) return false;
            EntityManager.RemoveComponent<LandfillClosureState>(entity);
            EntityManager.RemoveComponent<LandfillCappingPlan>(entity);
            if (EntityManager.HasComponent<LandfillCappingProgress>(entity))
                EntityManager.RemoveComponent<LandfillCappingProgress>(entity);
            LandfillSurfacePrototype.ClearFirstCoverProgress(EntityManager, entity);
            if (EntityManager.HasComponent<LandfillWastePropSuppression>(entity))
                EntityManager.RemoveComponent<LandfillWastePropSuppression>(entity);
            ClearCappingPropChoices(entity);
            if (EntityManager.HasComponent<LandfillCoverExpectation>(entity))
                EntityManager.RemoveComponent<LandfillCoverExpectation>(entity);
            if (EntityManager.HasComponent<LandfillConversionWork>(entity))
                EntityManager.RemoveComponent<LandfillConversionWork>(entity);
            if (EntityManager.HasComponent<LandfillConversionTransition>(entity))
                EntityManager.RemoveComponent<LandfillConversionTransition>(entity);
            if (EntityManager.HasComponent<LandfillWorkPolicy>(entity))
                EntityManager.RemoveComponent<LandfillWorkPolicy>(entity);
            if (EntityManager.HasComponent<LandfillMaterialInventory>(entity))
                EntityManager.RemoveComponent<LandfillMaterialInventory>(entity);
            return true;
        }

        private void ClearCappingPropChoices(Entity facility)
        {
            if (EntityManager.HasComponent<LandfillCappingPropChoice>(facility))
                EntityManager.RemoveComponent<LandfillCappingPropChoice>(facility);
            if (EntityManager.HasBuffer<LandfillApprovedWastePrefab>(facility))
                EntityManager.RemoveComponent<LandfillApprovedWastePrefab>(facility);
        }
    }
}
