using Game;
using Game.Prefabs;
using Unity.Collections;
using Unity.Entities;
using UnityEngine.Scripting;

namespace LANDFILLLIFECYCLE
{
    /// <summary>
    /// Harmless first test system.
    ///
    /// It only searches for placed garbage facilities whose prefab is marked
    /// as long-term storage. It does not change any entities or save data.
    /// </summary>
    public partial class LandfillDetectionSystem : GameSystemBase
    {
        private EntityQuery m_GarbageFacilityQuery;
        private bool m_DetectionCompleted;

        [Preserve]
        protected override void OnCreate()
        {
            base.OnCreate();

            m_GarbageFacilityQuery = GetEntityQuery(
                ComponentType.ReadOnly<Game.Buildings.GarbageFacility>(),
                ComponentType.ReadOnly<PrefabRef>(),
                ComponentType.Exclude<Game.Tools.Temp>(),
                ComponentType.Exclude<Game.Common.Deleted>()
            );

            RequireForUpdate(m_GarbageFacilityQuery);

            Mod.log.Info(
                "LandfillDetectionSystem created; waiting for a placed landfill."
            );
        }

        public override int GetUpdateInterval(SystemUpdatePhase phase)
        {
            // There is no reason to perform this harmless test every frame.
            return 256;
        }

        [Preserve]
        protected override void OnUpdate()
        {
            if (m_DetectionCompleted)
            {
                return;
            }

            NativeArray<Entity> facilities =
                m_GarbageFacilityQuery.ToEntityArray(Allocator.Temp);

            int garbageFacilityCount = 0;
            int landfillCount = 0;

            for (int i = 0; i < facilities.Length; i++)
            {
                Entity facilityEntity = facilities[i];

                PrefabRef prefabRef =
                    EntityManager.GetComponentData<PrefabRef>(facilityEntity);

                if (!EntityManager.HasComponent<GarbageFacilityData>(
                        prefabRef.m_Prefab))
                {
                    continue;
                }

                garbageFacilityCount++;

                GarbageFacilityData facilityData =
                    EntityManager.GetComponentData<GarbageFacilityData>(
                        prefabRef.m_Prefab);

                if (!facilityData.m_LongTermStorage)
                {
                    continue;
                }

                landfillCount++;

                Mod.log.Info(
                    $"Landfill detected: " +
                    $"Entity={facilityEntity}; " +
                    $"GarbageCapacity={facilityData.m_GarbageCapacity}; " +
                    $"VehicleCapacity={facilityData.m_VehicleCapacity}; " +
                    $"TransportCapacity={facilityData.m_TransportCapacity}; " +
                    $"ProcessingSpeed={facilityData.m_ProcessingSpeed}; " +
                    $"LongTermStorage={facilityData.m_LongTermStorage}"
                );
            }

            facilities.Dispose();

            // Keep watching if the city currently contains garbage facilities
            // but no actual long-term-storage landfill.
            if (landfillCount == 0)
            {
                return;
            }

            Mod.log.Info(
                $"Landfill detection completed successfully. " +
                $"Garbage facilities examined={garbageFacilityCount}; " +
                $"landfills detected={landfillCount}."
            );

            m_DetectionCompleted = true;

            // The test has succeeded, so this system no longer needs to run.
            Enabled = false;
        }
    }
}