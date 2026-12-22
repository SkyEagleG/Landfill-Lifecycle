using Colossal.IO.AssetDatabase;
using Colossal.Logging;
using Game;
using Game.Input;
using Game.Modding;
using Game.SceneFlow;
using Unity.Entities;

namespace LANDFILLLIFECYCLE
{
    public class Mod : IMod
    {
        public static ILog log = LogManager.GetLogger(
            $"{nameof(LANDFILLLIFECYCLE)}.{nameof(Mod)}").SetShowsErrorsInUI(false);

        private Setting m_Setting;
        public static Setting CurrentSettings { get; private set; }
        public static ProxyAction m_ButtonAction;
        public static ProxyAction m_ManagementAction;
        internal const string ReleaseLabel = "V0.6 Beta Early Access";
        public const string kButtonActionName = "ButtonBinding";
        public const string kManagementActionName = "ManagementWindowBinding";
        public const string kOverviewActionName = "OverviewTab";
        public const string kRegistryActionName = "RegistryTab";
        public const string kSelectedActionName = "SelectedTab";
        public const string kPlanningActionName = "PlanningTab";
        public const string kNotificationsActionName = "NotificationsTab";
        public const string kPreCappingActionName = "PreCappingTab";
        public const string kCappingActionName = "CappingTab";
        public const string kPostClosureActionName = "PostClosureTab";
        public const string kConversionActionName = "ConversionTab";
        public static bool DetailedLoggingEnabled =>
            CurrentSettings == null || CurrentSettings.DetailedLogging;

        public void OnLoad(UpdateSystem updateSystem)
        {
            log.Info(nameof(OnLoad));
            LandfillParks514.ParkSystems.OnLoad(updateSystem);
            log.Info($"Landfill Lifecycle {ReleaseLabel} initializing.");
            LandfillManagementController.Reset();
            if (GameManager.instance.modManager.TryGetExecutableAsset(this, out var asset))
                log.Info($"Current mod asset at {asset.path}");

            updateSystem.UpdateAt<SelectedLandfillDetectionSystem>(SystemUpdatePhase.GameSimulation);
            updateSystem.UpdateAt<LandfillClosureSystem>(SystemUpdatePhase.GameSimulation);
            updateSystem.UpdateBefore<LandfillProcessingPrototype, Game.Simulation.GarbageFacilityAISystem>(
                SystemUpdatePhase.GameSimulation);
            updateSystem.UpdateBefore<LandfillTransferProtection, Game.Simulation.GarbageTransferDispatchSystem>(
                SystemUpdatePhase.GameSimulation);
            updateSystem.UpdateAt<LandfillConversionSystem>(SystemUpdatePhase.GameSimulation);
            updateSystem.UpdateAt<LandfillPreparationSystem>(SystemUpdatePhase.GameSimulation);
            updateSystem.UpdateAt<LandfillPlayerOutwardConstruction>(SystemUpdatePhase.PreTool);
            updateSystem.UpdateBefore<LandfillNetworkOverride, Game.Tools.NetToolSystem>(SystemUpdatePhase.ToolUpdate);
            updateSystem.UpdateAfter<LandfillNetworkRestore, Game.Tools.NetToolSystem>(SystemUpdatePhase.ToolUpdate);
            updateSystem.UpdateBefore<LandfillAreaPlacementOverride, Game.Tools.AreaToolSystem>(SystemUpdatePhase.ToolUpdate);
            updateSystem.UpdateAfter<LandfillAreaPlacementRestore, Game.Tools.AreaToolSystem>(SystemUpdatePhase.ToolUpdate);
            updateSystem.UpdateAfter<LandfillCornerFenceHoldSystem, Game.Common.ModificationBarrier4B>(SystemUpdatePhase.Modification4B);
            updateSystem.UpdateAfter<LandfillFenceDisplaySystem, Game.Common.ModificationBarrier5>(SystemUpdatePhase.Modification5);
            updateSystem.UpdateAt<LandfillLifecycleUISystem>(SystemUpdatePhase.UIUpdate);
#if LANDFILL_PREPARATION_TRIAL
            if (LandfillPreparationTrial.Configured)
            {
                updateSystem.UpdateAt<LandfillPreparationTrial>(SystemUpdatePhase.PreTool);
                updateSystem.UpdateBefore<ShoulderFenceTrialGuard, Game.Rendering.BatchDataSystem>(SystemUpdatePhase.Rendering);
                updateSystem.UpdateAfter<ShoulderStockFenceBirthGuard, Game.Common.ModificationBarrier4B>(SystemUpdatePhase.Modification4B);
            }
#endif

            updateSystem.UpdateAt<LandfillSurfaceTool>(SystemUpdatePhase.ToolUpdate);
            updateSystem.UpdateBefore<LandfillSurfacePrototype, LandfillSurfaceTool>(SystemUpdatePhase.ToolUpdate);
            updateSystem.UpdateAt<LandfillSurfaceRemoval>(SystemUpdatePhase.PreTool);
            updateSystem.UpdateAt<LandfillPlaceholderCleanupSystem>(SystemUpdatePhase.PreTool);
            updateSystem.UpdateAt<LandfillSurfaceUI>(SystemUpdatePhase.UIUpdate);

            updateSystem.UpdateBefore<LandfillWastePropSystem, Game.Tools.GenerateObjectsSystem>(SystemUpdatePhase.Modification1);
            updateSystem.UpdateBefore<LandfillWastePropRelocationGuard, Game.Objects.SubObjectSystem>(SystemUpdatePhase.Modification2B);
            updateSystem.UpdateAfter<LandfillWastePropRelocationRestore, Game.Objects.SubObjectSystem>(SystemUpdatePhase.Modification2B);

            m_Setting = new Setting(this);
            CurrentSettings = m_Setting;
            m_Setting.RegisterInOptionsUI();
            GameManager.instance.localizationManager.AddSource("en-US", new LocaleEN(m_Setting));
            m_Setting.RegisterKeyBindings();

            m_ButtonAction = m_Setting.GetAction(kButtonActionName);
            m_ButtonAction.shouldBeEnabled = true;
            m_ButtonAction.onInteraction += (_, phase) =>
            {
                if (phase.ToString() == "Performed")
                {
                    log.Info("PRE-CAPPING KEYBINDING ACTIVATED");
                    World.DefaultGameObjectInjectionWorld?.GetExistingSystemManaged<LandfillLifecycleUISystem>()?.BeginPreCapping();
                }
            };

            m_ManagementAction = m_Setting.GetAction(kManagementActionName);
            m_ManagementAction.shouldBeEnabled = true;
            m_ManagementAction.onInteraction += (_, phase) =>
            {
                if (phase.ToString() == "Performed")
                    LandfillManagementController.ToggleWindow();
            };

            BindTab(kOverviewActionName, "overview");
            BindTab(kRegistryActionName, "landfills");
            BindTab(kSelectedActionName, "management");
            BindTab(kPlanningActionName, "landfill planning");
            BindTab(kNotificationsActionName, "notifications");
            BindTab(kPreCappingActionName, "Pre-capping");
            BindTab(kCappingActionName, "Capping");
            BindTab(kPostClosureActionName, "Post-closure");
            BindTab(kConversionActionName, "Conversion");

            AssetDatabase.global.LoadSettings(nameof(LANDFILLLIFECYCLE), m_Setting, new Setting(this));
            log.Info("Existing lifecycle systems and independent surface experiment registered.");
        }

        private void BindTab(string key, string tab)
        {
            ProxyAction action = m_Setting.GetAction(key);
            action.shouldBeEnabled = true;
            action.onInteraction += (_, phase) =>
            {
                if (phase.ToString() == "Performed" && GameManager.instance.gameMode == GameMode.Game &&
                    !GameManager.instance.isGameLoading)
                    LandfillManagementController.OpenTab(tab);
            };
        }

        public void OnDispose()
        {
            log.Info(nameof(OnDispose));
            LandfillManagementController.Reset();
            if (m_Setting != null)
            {
                m_Setting.UnregisterInOptionsUI();
                m_Setting = null;
            }
            CurrentSettings = null;
            log.Info("Mod disposed.");
        }
    }
}
