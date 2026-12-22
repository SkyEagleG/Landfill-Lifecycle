using Colossal.Serialization.Entities;
using Game;
using Game.Common;
using Game.Buildings;
using Game.Prefabs;
using Game.SceneFlow;
using Game.Simulation;
using Game.Tools;
using Game.UI.InGame;
using Unity.Entities;
using UnityEngine.Scripting;

namespace LANDFILLLIFECYCLE
{
    /// <summary>
    /// Landfill Lifecycle V5.
    ///
    /// Read-only selected-landfill detection and
    /// player-triggered Cap Landfill eligibility testing.
    ///
    /// Does not modify entities or save data.
    /// </summary>
    public partial class SelectedLandfillDetectionSystem : GameSystemBase
    {
        private static SelectedLandfillDetectionSystem s_Instance;

        private SelectedInfoUISystem m_SelectedInfoUISystem;
        private ToolSystem m_ToolSystem;

        private Entity m_LastSelectedEntity = Entity.Null;
        private Entity m_CheckedSelection;
        private string m_EligibilityResult = "";

        private bool m_HasLoggedFirstUpdate = false;

        private int m_UpdateCount = 0;

        [Preserve]
        protected override void OnCreate()
        {
            base.OnCreate();

            s_Instance = this;

            m_SelectedInfoUISystem =
                World.GetOrCreateSystemManaged<SelectedInfoUISystem>();

            m_ToolSystem =
                World.GetOrCreateSystemManaged<ToolSystem>();

            Mod.log.Info(
                "SelectedLandfillDetectionSystem created; " +
                "runtime diagnostic version 5."
            );
        }

        public override int GetUpdateInterval(
            SystemUpdatePhase phase)
        {
            return 1;
        }

        [Preserve]
        protected override void OnUpdate()
        {
            m_UpdateCount++;

            if (!m_HasLoggedFirstUpdate)
            {
                m_HasLoggedFirstUpdate = true;

                Mod.log.Info(
                    "DIAGNOSTIC V5: First OnUpdate executed."
                );
            }

            Entity selectedEntity = GetSelectedEntity();

            if (selectedEntity == m_LastSelectedEntity)
            {
                return;
            }

            m_LastSelectedEntity = selectedEntity;

            Mod.log.Info(
                $"DIAGNOSTIC V5 SELECTION: " +
                $"Entity={selectedEntity}."
            );

            if (selectedEntity != Entity.Null)
            {
                EvaluateLandfill(selectedEntity, false);
            }
        }

        private Entity GetSelectedEntity()
        {
            Entity uiSelected = Entity.Null;
            Entity toolSelected = Entity.Null;

            if (m_SelectedInfoUISystem != null)
            {
                uiSelected =
                    m_SelectedInfoUISystem.selectedEntity;
            }

            if (m_ToolSystem != null)
            {
                toolSelected =
                    m_ToolSystem.selected;
            }

            return uiSelected != Entity.Null
                ? uiSelected
                : toolSelected;
        }

        /// <summary>
        /// Called directly by the existing keybinding.
        ///
        /// Does not wait for the next simulation update.
        /// </summary>
        public static void RequestCapTest()
            => RequestCapTest(s_Instance == null ? Entity.Null : s_Instance.GetSelectedEntity());

        internal static void RequestCapTest(Entity selectedEntity)
        {
            if (s_Instance == null)
            {
                Mod.log.Warn(
                    "CAP V5 REJECTED: " +
                    "Diagnostic system is unavailable."
                );

                return;
            }

            s_Instance.m_CheckedSelection = selectedEntity;
            s_Instance.m_EligibilityResult = "";

            if (selectedEntity == Entity.Null)
            {
                s_Instance.LogRejected(true, "No landfill is selected.");
                return;
            }

            s_Instance.EvaluateLandfill(
                selectedEntity,
                true
            );
        }

        internal static string EligibilityResultFor(Entity selection) =>
            s_Instance != null && s_Instance.m_CheckedSelection == selection ? s_Instance.m_EligibilityResult : "";

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            m_CheckedSelection = Entity.Null;
            m_EligibilityResult = "";
        }

        /// <summary>
        /// Evaluates a selected entity.
        ///
        /// When capRequest is true, produces an explicit
        /// accepted/rejected Cap Landfill test result.
        /// </summary>
        private void EvaluateLandfill(
            Entity selectedEntity,
            bool capRequest)
        {
            if (!EntityManager.Exists(selectedEntity) ||
                EntityManager.HasComponent<Deleted>(selectedEntity) ||
                EntityManager.HasComponent<Temp>(selectedEntity))
            {
                LogRejected(
                    capRequest,
                    "Selected entity does not exist."
                );

                return;
            }

            if (!EntityManager.HasComponent<Building>(
                    selectedEntity))
            {
                LogRejected(
                    capRequest,
                    "Selected entity is not a building."
                );

                return;
            }

            if (!EntityManager.HasComponent<
                    Game.Buildings.GarbageFacility>(
                    selectedEntity))
            {
                LogRejected(
                    capRequest,
                    "This is not a landfill."
                );

                return;
            }

            if (!EntityManager.HasComponent<PrefabRef>(
                    selectedEntity))
            {
                LogRejected(
                    capRequest,
                    "Selected facility has no PrefabRef."
                );

                return;
            }

            PrefabRef prefabRef =
                EntityManager.GetComponentData<PrefabRef>(
                    selectedEntity);

            if (!EntityManager.Exists(prefabRef.m_Prefab))
            {
                LogRejected(
                    capRequest,
                    "Facility prefab does not exist."
                );

                return;
            }

            if (!EntityManager.HasComponent<GarbageFacilityData>(
                    prefabRef.m_Prefab))
            {
                LogRejected(
                    capRequest,
                    "Prefab has no GarbageFacilityData."
                );

                return;
            }

            GarbageFacilityData facilityData =
                EntityManager.GetComponentData<GarbageFacilityData>(
                    prefabRef.m_Prefab);

            if (!facilityData.m_LongTermStorage)
            {
                LogRejected(
                    capRequest,
                    "This garbage facility is not a landfill."
                );

                return;
            }

            Game.Buildings.GarbageFacility runtimeGarbage =
                EntityManager.GetComponentData<
                    Game.Buildings.GarbageFacility>(
                    selectedEntity);

            bool isFull =
                (runtimeGarbage.m_Flags &
                 GarbageFacilityFlags.IsFull) != 0;

            bool hasAvailableSpace =
                (runtimeGarbage.m_Flags &
                 GarbageFacilityFlags.HasAvailableSpace) != 0;

            Building building =
                EntityManager.GetComponentData<Building>(
                    selectedEntity);

            bool empty =
                BuildingUtils.CheckOption(
                    building,
                    BuildingOption.Empty
                );

            bool inactive =
                BuildingUtils.CheckOption(
                    building,
                    BuildingOption.Inactive
                );

            Mod.log.Info(
                $"LANDFILL SNAPSHOT V5: " +
                $"Entity={selectedEntity}; " +
                $"VanillaIsFullFlag={isFull}; " +
                $"HasAvailableSpace={hasAvailableSpace}; " +
                $"Empty={empty}; " +
                $"Inactive={inactive}; " +
                $"GarbageCapacity={facilityData.m_GarbageCapacity}."
            );

            if (Mod.DetailedLoggingEnabled)
                LandfillGeometryDiagnostics.LogSnapshot(EntityManager, selectedEntity);

            if (!capRequest)
            {
                return;
            }

            var closure = World.GetExistingSystemManaged<LandfillClosureSystem>();
            if (closure == null)
            {
                LogRejected(true, "Landfill lifecycle state is unavailable.");
                return;
            }
            if (!closure.TryReadStorage(selectedEntity, out long waste, out long capacity))
            {
                LogRejected(true, "Live landfill storage is unavailable.");
                return;
            }
            var simulation = World.GetExistingSystemManaged<SimulationSystem>();
            Mod.log.Info($"ELIGIBILITY STORAGE facility={selectedEntity} waste={waste} capacity={capacity} " +
                $"vanillaFullFlag={isFull} speed={simulation?.selectedSpeed} frame={simulation?.frameIndex}");
            if (waste < capacity)
            {
                LogRejected(true, "Landfill is not full.");
                return;
            }
            var phase = closure.GetPhase(selectedEntity);
            if (phase != LandfillLifecyclePhase.Operating)
            {
                LogRejected(true, $"Landfill is already {phase.ToString().ToLowerInvariant()}.");
                return;
            }

            m_EligibilityResult = "Eligible for Pre-capping. This landfill is full and operating.";
            Mod.log.Info(
                $"CAP V5 ACCEPTED: " +
                $"Landfill {selectedEntity} is full. " +
                $"Empty={empty}; " +
                $"Inactive={inactive}. " +
                "Read-only test successful. " +
                "No closure performed."
            );
        }

        private void LogRejected(
            bool capRequest,
            string reason)
        {
            if (capRequest)
            {
                m_EligibilityResult = reason switch
                {
                    "No landfill is selected." or "Selected entity does not exist." or "Selected entity is not a building."
                        or "This is not a landfill." or "This garbage facility is not a landfill."
                        => "Select a landfill to check its eligibility.",
                    "Selected facility has no PrefabRef." or "Facility prefab does not exist." or "Prefab has no GarbageFacilityData."
                        => "The game could not identify this facility. Select the main landfill building and try again.",
                    "Landfill is not full." => "Wait until the landfill reaches full capacity, then check again.",
                    _ => reason
                };
                Mod.log.Info(
                    $"CAP V5 REJECTED: {reason}"
                );
            }
            else
            {
                Mod.log.Info(
                    $"DIAGNOSTIC V5: {reason}"
                );
            }
        }

        [Preserve]
        protected override void OnDestroy()
        {
            if (s_Instance == this)
            {
                s_Instance = null;
            }

            Mod.log.Info(
                $"SelectedLandfillDetectionSystem V5 disposed. " +
                $"TotalUpdates={m_UpdateCount}."
            );

            base.OnDestroy();
        }
    }
}
