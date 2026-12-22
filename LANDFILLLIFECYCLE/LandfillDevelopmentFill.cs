using System;
using Game.Areas;
using Game.Common;
using Game.Economy;
using Game.Prefabs;
using Game.Simulation;
using Unity.Entities;

namespace LANDFILLLIFECYCLE
{
    public partial class LandfillClosureSystem
    {
        internal void FillGarbageStorage(Entity facility, Entity lot, long deficit)
        {
            if (!EntityManager.HasComponent<Owner>(lot) ||
                EntityManager.GetComponentData<Owner>(lot).m_Owner != facility)
                throw new InvalidOperationException("Storage ownership differs.");

            var data = EntityManager.GetComponentData<Storage>(lot);
            Entity prefab = EntityManager.GetComponentData<PrefabRef>(lot).m_Prefab;
            int lotCapacity = AreaUtils.CalculateStorageCapacity(EntityManager.GetComponentData<Geometry>(lot),
                EntityManager.GetComponentData<StorageAreaData>(prefab));
            int toLot = (int)Math.Min(deficit, Math.Max(0L, (long)lotCapacity - data.m_Amount));
            long remainder = deficit - toLot;
            if (remainder != 0 && !EntityManager.HasBuffer<Resources>(facility))
                throw new InvalidOperationException("The facility has no verified building garbage buffer.");

            int buildingAmount = remainder == 0 ? 0 : checked((int)(remainder +
                EconomyUtils.GetResources(Resource.Garbage, EntityManager.GetBuffer<Resources>(facility, true))));
            data.m_Amount += toLot;
            EntityManager.SetComponentData(lot, data);
            if (remainder != 0)
                EconomyUtils.SetResources(Resource.Garbage, EntityManager.GetBuffer<Resources>(facility), buildingAmount);
        }

        internal void RefreshFilledLotTerrain(Entity lot)
        {
            if (!EntityManager.HasComponent<Updated>(lot))
                EntityManager.AddComponent<Updated>(lot);
            var bounds = EntityManager.GetComponentData<Geometry>(lot).m_Bounds.xz;
            World.GetOrCreateSystemManaged<TerrainSystem>().OnAreaChanged(in bounds);
        }
    }

    public partial class LandfillLifecycleUISystem
    {
        internal string FillLandfillForDevelopment(Entity facility)
        {
            if (!DevelopmentPropsAvailable || m_Surface.Busy || !m_Closure.IsLandfill(facility) ||
                m_Closure.GetPhase(facility) != LandfillLifecyclePhase.Operating)
                return "Select an operating landfill while Development controls are enabled.";
#if LANDFILL_PREPARATION_TRIAL
            if (World.GetExistingSystemManaged<LandfillPreparationTrial>()?.TimedButtonRunning(facility) == true)
                return "Wait for the active grading or cover work before filling this landfill.";
#endif
            if (m_Preparation.PlatSurveyProgress > 0 || m_EngineerCheckSite == facility ||
                (m_Preparation.TryRead(facility, out var project) && (project.CoverQueued ||
                    (project.Phase != PreparationPhase.Surveyed && project.Phase != PreparationPhase.Ready))))
                return "Finish or cancel the existing survey or preparation work before filling this landfill.";
            if (!m_Closure.TryReadStorage(facility, out long waste, out long capacity))
                return "Live landfill storage is unavailable.";
            if (waste >= capacity) return "The selected landfill is already full.";

            try
            {
                m_Surface.ReadGradingPolygon(facility, out Entity lot);
                m_Closure.FillGarbageStorage(facility, lot, capacity - waste);
                m_Closure.RefreshFilledLotTerrain(lot);
                Mod.log.Info($"DEVELOPMENT LANDFILL FILL facility={facility} lot={lot} before={waste} capacity={capacity}");
                return "Selected landfill filled to capacity. Native terrain refresh requested.";
            }
            catch (InvalidOperationException error)
            {
                return $"Fill could not start. {error.Message}";
            }
        }
    }
}
