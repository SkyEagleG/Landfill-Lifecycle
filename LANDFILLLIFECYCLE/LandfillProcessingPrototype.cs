using System;
using System.Reflection;
using Game;
using Game.Buildings;
using Game.Common;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using GarbageFacility = Game.Buildings.GarbageFacility;

namespace LANDFILLLIFECYCLE
{
    // Derived from the saved lifecycle phase before the vanilla query runs.
    public struct LandfillProcessingExcluded : IComponentData { }

    public partial class LandfillProcessingPrototype : GameSystemBase
    {
        private static readonly FieldInfo BuildingQueryField = typeof(GarbageFacilityAISystem)
            .GetField("m_BuildingQuery", BindingFlags.Instance | BindingFlags.NonPublic);

        private GarbageFacilityAISystem m_Vanilla;
        private LandfillClosureSystem m_Closure;
        private EntityQuery m_Original;
        private EntityQuery m_Filtered;
        private EntityQuery m_Tracked;
        private bool m_Installed;
        private string m_LastFailure;
        private Entity m_ControlPrefab;
        private int m_ControlSamplesRemaining;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Vanilla = World.GetOrCreateSystemManaged<GarbageFacilityAISystem>();
            m_Closure = World.GetOrCreateSystemManaged<LandfillClosureSystem>();
            using var tracked = new EntityQueryBuilder(Allocator.Temp)
                .WithAny<LandfillClosureState, LandfillProcessingExcluded, LandfillOutwardConstructionWork, LandfillPreGrade, LandfillRegradeWork>();
            m_Tracked = GetEntityQuery(tracked);
        }

        public override int GetUpdateInterval(SystemUpdatePhase phase) => 256;
        public override int GetUpdateOffset(SystemUpdatePhase phase) => 80;

        internal bool QueryReady()
        {
            try
            {
                if (BuildingQueryField?.FieldType != typeof(EntityQuery) ||
                    m_Vanilla.GetUpdateInterval(SystemUpdatePhase.GameSimulation) != 256 ||
                    m_Vanilla.GetUpdateOffset(SystemUpdatePhase.GameSimulation) != 80)
                    return Fail("Vanilla garbage scheduling shape changed.");

                var current = (EntityQuery)BuildingQueryField.GetValue(m_Vanilla);
                if (!EntityManager.IsQueryValid(current))
                    return Fail("Vanilla garbage query is invalid.");

                if (m_Installed)
                    return current.Equals(m_Filtered) || Fail("Vanilla garbage query changed after installation.");

                using var original = new EntityQueryBuilder(Allocator.Temp)
                    .WithAll<GarbageFacility, ServiceDispatch>().WithNone<Temp, Deleted>();
                if (!current.CompareQuery(original))
                    return Fail("Vanilla garbage query differs from the expected query.");

                using var filtered = new EntityQueryBuilder(Allocator.Temp)
                    .WithAll<GarbageFacility, ServiceDispatch>()
                    .WithNone<Temp, Deleted, LandfillProcessingExcluded>();
                m_Original = current;
                m_Filtered = m_Vanilla.GetEntityQuery(filtered);
                if (!EntityManager.IsQueryValid(m_Filtered) || !m_Filtered.CompareQuery(filtered))
                    return Fail("Candidate query could not be validated.");

                BuildingQueryField.SetValue(m_Vanilla, m_Filtered);
                if (!m_Filtered.Equals((EntityQuery)BuildingQueryField.GetValue(m_Vanilla)))
                    return Fail("Candidate query readback failed.");

                m_Installed = true;
                Mod.log.Info("processing prototype installed its facility query.");
                return true;
            }
            catch (Exception error)
            {
                return Fail($"Query setup failed: {error.Message}");
            }
        }

        protected override void OnUpdate()
        {
            if (!QueryReady())
                return;
            World.GetExistingSystemManaged<LandfillTransferProtection>()?.BeforeFacilityTick();

            try
            {
                using var entities = m_Tracked.ToEntityArray(Allocator.Temp);
                foreach (Entity entity in entities)
                {
                    bool marked = EntityManager.HasComponent<LandfillProcessingExcluded>(entity);
                    var phase = m_Closure.GetPhase(entity);
                    bool exclude = phase == LandfillLifecyclePhase.Capping || phase == LandfillLifecyclePhase.Closed ||
                        EntityManager.HasComponent<LandfillOutwardConstructionWork>(entity) ||
                        EntityManager.HasComponent<LandfillRegradeWork>(entity) ||
                        LandfillClosureSystem.PreGradeHolding(EntityManager, entity);
                    if (exclude && !marked)
                        EntityManager.AddComponent<LandfillProcessingExcluded>(entity);
                    else if (!exclude && marked)
                        EntityManager.RemoveComponent<LandfillProcessingExcluded>(entity);

                    if (exclude && (!m_Original.Matches(entity) || m_Filtered.Matches(entity)))
                    {
                        Fail($"Cannot verify facility exclusion for {entity} in {phase}.");
                        continue;
                    }

                    if (!exclude)
                        continue;

                    var facility = EntityManager.GetComponentData<GarbageFacility>(entity);
                    int previousRate = facility.m_ProcessingRate;
                    if (previousRate != 0)
                    {
                        // The vanilla UI reads this result. A skipped facility has no new result to publish.
                        facility.m_ProcessingRate = 0;
                        EntityManager.SetComponentData(entity, facility);
                    }

                    if (!marked || previousRate != 0)
                    {
                        var building = EntityManager.GetComponentData<Building>(entity);
                        bool inactive = BuildingUtils.CheckOption(building, BuildingOption.Inactive);
                        Mod.log.Info($"cutoff sample entity={entity} phase={phase} vanillaMatch=False inactive={inactive} previousRate={previousRate} reportedRate=0");
                        m_ControlPrefab = EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab;
                        m_ControlSamplesRemaining = 4;
                    }
                }

                SampleOperatingControl();
            }
            catch (Exception error)
            {
                Fail($"Facility exclusion could not be verified: {error.Message}");
            }
        }

        private void SampleOperatingControl()
        {
            if (m_ControlSamplesRemaining <= 0)
                return;

            m_ControlSamplesRemaining--;
            using var operational = m_Filtered.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in operational)
            {
                if (!EntityManager.HasComponent<PrefabRef>(entity) ||
                    EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab != m_ControlPrefab ||
                    m_Closure.GetPhase(entity) != LandfillLifecyclePhase.Operating)
                    continue;

                var building = EntityManager.GetComponentData<Building>(entity);
                if (BuildingUtils.CheckOption(building, BuildingOption.Inactive))
                    continue;

                var facility = EntityManager.GetComponentData<GarbageFacility>(entity);
                Mod.log.Info($"operational control entity={entity} prefab={m_ControlPrefab} vanillaMatch=True inactive=False lastVanillaRate={facility.m_ProcessingRate}");
            }
        }

        private bool Fail(string reason)
        {
            if (m_LastFailure != reason)
                Mod.log.Warn($"processing protection unavailable. {reason}");
            m_LastFailure = reason;
            return false;
        }

        protected override void OnDestroy()
        {
            if (m_Installed && EntityManager.IsQueryValid(m_Original) &&
                m_Filtered.Equals((EntityQuery)BuildingQueryField.GetValue(m_Vanilla)))
                BuildingQueryField.SetValue(m_Vanilla, m_Original);
            base.OnDestroy();
        }
    }
}
