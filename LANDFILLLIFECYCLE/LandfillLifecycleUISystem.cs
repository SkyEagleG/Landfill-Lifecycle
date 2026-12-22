using Colossal.UI.Binding;
using Colossal.Serialization.Entities;
using Game;
using Game.Common;
using System.Collections.Generic;
using Game.SceneFlow;
using Game.Simulation;
using Game.Tools;
using Game.UI;
using Game.UI.InGame;
using Unity.Entities;
using UnityEngine.Scripting;

namespace LANDFILLLIFECYCLE
{
    internal enum LandfillNotice
    {
        CappingComplete, DeliveryBlocked, Full, PreCappingStarted, PreCappingComplete,
        PreConversionStarted, ConversionStarted, ConversionComplete, RedesignStarted, RedesignComplete,
        RezoningRequested, DemolitionStarted, DemolitionComplete, ResetToClosed, DemolitionAborted,
        PropReviewTimedOut, PropReviewOpened, PropReviewClosingSoon,
        PropReviewTimedOutKeeping, PropReviewTimedOutRemoving, EngineeringBlocked, RecommendedGradeReady
    }

    /// <summary>
    /// V5.4 UI bridge. State changes are experimental and do NOT close facilities.
    /// </summary>
    public partial class LandfillLifecycleUISystem : UISystemBase
    {
        private const string Group = "landfillLifecycle";
        private SelectedInfoUISystem m_SelectedInfo;
        private ToolSystem m_ToolSystem;
        private LandfillClosureSystem m_Closure;
        private LandfillSurfacePrototype m_Surface;
        private SimulationSystem m_Simulation;
        private int m_RefreshCounter;
        private readonly System.Collections.Generic.HashSet<Entity> m_EngineeringIssues = new();
        private readonly System.Collections.Generic.HashSet<Entity> m_AnnouncedIssues = new();
        private ValueBinding<int> m_EngineeringCount;
        private int m_LoadRevision;
        private enum LifecycleAction { Single, Staged, Close, Reset, Abort, Recover, SingleCoverTest, StagedCoverTest }
        private LifecycleAction? m_PendingAction;
        private Entity m_PhaseTarget;
        private string m_PhaseResult = "";

        private ValueBinding<bool> m_Open;
        private ValueBinding<bool> m_Minimized;
        private ValueBinding<bool> m_IsLandfill, m_HasSelectedBuilding;
        private ValueBinding<int> m_UnreadNotifications;
        private ValueBinding<bool> m_AutoClearNoticesBinding;
        private bool m_AutoClearNotices;
        private const uint NoticeLifetime = 300 * CoverStageClock.TicksPerSecond;
        private ValueBinding<int> m_InputLevel, m_CappingInputs;
        private ValueBinding<string> m_CappingEstimate;
        private Entity m_CappingEstimateSite;
        private ValueBinding<string> m_Notifications, m_TabShortcut, m_JumpFeedback;
        private readonly List<(uint frame, string json)> m_NoticeEntries = new List<(uint, string)>();
        private int m_NoticeCount;
        private HashSet<Entity> m_FullSites = new HashSet<Entity>();
        private HashSet<Entity> m_LatestFullSites = new HashSet<Entity>();
        private string m_NoticePayload = "[]";
        private ValueBinding<bool> m_CanCap;
        private ValueBinding<string> m_SelectedStatus;
        private ValueBinding<string> m_SelectedPhase;
        private ValueBinding<string> m_EligibilityResult;
        private ValueBinding<string> m_PhaseActionResult;
        private ValueBinding<string> m_CappingStatus;
        private ValueBinding<string> m_CappingAbortStatus;
        private ValueBinding<string> m_CappingCoverProgress;
        private ValueBinding<string> m_CappingGauges, m_DisplayStage;
        private ValueBinding<bool> m_CanPauseCapping, m_CappingPaused;
        private ValueBinding<bool> m_BackgroundCover;
        private ValueBinding<bool> m_CappingSlotAvailable;
        private ValueBinding<bool> m_IntegratedCapping;
        private ValueBinding<bool> m_CanCloseAreaToolAndRetry;
        private ValueBinding<bool> m_CanAbortCapping, m_CanRetryCapping, m_CanRecoverCapping, m_CappingTerrainReviewBlocked;
        private ValueBinding<string> m_CappingPropDecision;
        private ValueBinding<int> m_SelectedId;
        private ValueBinding<int> m_LoadRevisionBinding;
        private ValueBinding<string> m_SelectedLandfillKey;
        private ValueBinding<string> m_LiveStorage;
        private long m_LastWaste = -1, m_LastCapacity = -1;
        private ValueBinding<int> m_Total;
        private ValueBinding<int> m_Operating;
        private ValueBinding<int> m_Capping;
        private ValueBinding<int> m_Closed;
        private ValueBinding<int> m_PreCapping, m_PreConversion, m_Converting, m_Converted, m_MeadowConverted, m_ReserveConverted, m_SolarConverted;
        private ValueBinding<int> m_InactiveCount, m_FullCount, m_PreGradeCount, m_SelectedInactive;
        private ValueBinding<string> m_Registry;
        private ValueBinding<bool> m_ShowLauncher, m_ShowUnifiedLauncher, m_ShowTopLauncher, m_ShowDevelopmentTab;
        private ValueBinding<bool> m_ShowSelectedCard;
        private ValueBinding<bool> m_CompactWindow;
        private ValueBinding<bool> m_ShowRegistry;
        private ValueBinding<bool> m_AllowDevReset;
        private uint m_ObservedManagementOpen;

        [Preserve]
        protected override void OnCreate()
        {
            base.OnCreate();
            m_SelectedInfo = World.GetOrCreateSystemManaged<SelectedInfoUISystem>();
            m_ToolSystem = World.GetOrCreateSystemManaged<ToolSystem>();
            m_Closure = World.GetOrCreateSystemManaged<LandfillClosureSystem>();
            m_Surface = World.GetOrCreateSystemManaged<LandfillSurfacePrototype>();
            m_Simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            World.GetOrCreateSystemManaged<SelectedLandfillDetectionSystem>();

            AddBinding(m_Open = new ValueBinding<bool>(Group, "isOpen", false));
            AddBinding(m_Minimized = new ValueBinding<bool>(Group, "isMinimized", false));
            AddBinding(m_IsLandfill = new ValueBinding<bool>(Group, "isLandfill", false));
            AddBinding(m_HasSelectedBuilding = new ValueBinding<bool>(Group, "hasSelectedBuilding", false));
            AddBinding(m_UnreadNotifications = new ValueBinding<int>(Group, "unreadNotifications", 0));
            AddBinding(m_Notifications = new ValueBinding<string>(Group, "notifications", "[]"));
            AddBinding(m_AutoClearNoticesBinding = new ValueBinding<bool>(Group, "autoClearNotices", false));
            AddBinding(m_JumpFeedback = new ValueBinding<string>(Group, "jumpFeedback", ""));
            AddBinding(m_TabShortcut = new ValueBinding<string>(Group, "tabShortcut", ""));
            AddBinding(m_CanCap = new ValueBinding<bool>(Group, "canCap", false));
            AddBinding(m_SelectedStatus = new ValueBinding<string>(Group, "selectedStatus", "No landfill selected"));
            AddBinding(m_SelectedPhase = new ValueBinding<string>(Group, "selectedPhase", "Operating"));
            AddBinding(m_EligibilityResult = new ValueBinding<string>(Group, "eligibilityResult", ""));
            AddBinding(m_PhaseActionResult = new ValueBinding<string>(Group, "phaseActionResult", ""));
            AddBinding(m_CappingStatus = new ValueBinding<string>(Group, "cappingStatus", ""));
            AddBinding(m_CappingAbortStatus = new ValueBinding<string>(Group, "cappingAbortStatus", ""));
            AddBinding(m_CappingCoverProgress = new ValueBinding<string>(Group, "cappingCoverProgress", ""));
            AddBinding(m_CappingGauges = new ValueBinding<string>(Group, "cappingGauges", ""));
            AddBinding(m_DisplayStage = new ValueBinding<string>(Group, "displayStage", "Operating"));
            AddBinding(m_CanPauseCapping = new ValueBinding<bool>(Group, "canPauseCapping", false));
            AddBinding(m_BackgroundCover = new ValueBinding<bool>(Group,"backgroundCover",false));
            AddBinding(new TriggerBinding(Group,"toggleBackgroundCover",()=>m_Surface.ToggleToolWait(GetSelected())));
            AddBinding(m_CappingPaused = new ValueBinding<bool>(Group, "cappingPaused", false));
            AddBinding(m_CappingEstimate = new ValueBinding<string>(Group, "cappingEstimate", "[20,48,40,24,36,20]"));
            AddBinding(m_InputLevel = new ValueBinding<int>(Group, "inputLevel", (int)LifecycleInputLevel.Balanced));
            AddBinding(m_CappingInputs = new ValueBinding<int>(Group, "cappingInputs", (int)LifecycleInputLevel.Balanced));
            AddBinding(m_CappingSlotAvailable = new ValueBinding<bool>(Group, "cappingSlotAvailable", false));
            AddBinding(m_IntegratedCapping = new ValueBinding<bool>(Group, "integratedCapping", false));
            AddBinding(m_CanCloseAreaToolAndRetry = new ValueBinding<bool>(Group, "canCloseAreaToolAndRetry", false));
            AddBinding(m_CanAbortCapping = new ValueBinding<bool>(Group, "canAbortCapping", false));
            AddBinding(m_CanRetryCapping = new ValueBinding<bool>(Group, "canRetryCapping", false));
            AddBinding(m_CappingTerrainReviewBlocked = new ValueBinding<bool>(Group, "cappingTerrainReviewBlocked", false));
            AddBinding(m_CanRecoverCapping = new ValueBinding<bool>(Group, "canRecoverCapping", false));
            AddBinding(m_CappingPropDecision = new ValueBinding<string>(Group, "cappingPropDecision", ""));
            AddBinding(m_SelectedId = new ValueBinding<int>(Group, "selectedId", -1));
            AddBinding(m_LoadRevisionBinding = new ValueBinding<int>(Group, "loadRevision", 0));
            AddBinding(m_SelectedLandfillKey = new ValueBinding<string>(Group, "selectedLandfillKey", ""));
            AddBinding(m_LiveStorage = new ValueBinding<string>(Group, "liveStorage", ""));
            RegisterConversionBindings();
            RegisterPlanningBindings();
            AddBinding(m_Total = new ValueBinding<int>(Group, "total", 0));
            AddBinding(m_Operating = new ValueBinding<int>(Group, "operating", 0));
            AddBinding(m_Capping = new ValueBinding<int>(Group, "capping", 0));
            AddBinding(m_Closed = new ValueBinding<int>(Group, "closed", 0));
            AddBinding(m_PreCapping = new ValueBinding<int>(Group, "preCapping", 0));
            AddBinding(m_PreConversion = new ValueBinding<int>(Group, "preConversion", 0));
            AddBinding(m_Converting = new ValueBinding<int>(Group, "converting", 0));
            AddBinding(m_Converted = new ValueBinding<int>(Group, "converted", 0));
            AddBinding(m_ReserveConverted = new ValueBinding<int>(Group, "reserveConverted", 0));
            AddBinding(m_MeadowConverted = new ValueBinding<int>(Group, "meadowConverted", 0));
            AddBinding(m_SolarConverted = new ValueBinding<int>(Group, "solarConverted", 0));
            AddBinding(m_InactiveCount = new ValueBinding<int>(Group, "inactiveCount", 0));
            AddBinding(m_FullCount = new ValueBinding<int>(Group, "fullCount", 0));
            AddBinding(m_PreGradeCount = new ValueBinding<int>(Group, "preGradeCount", 0));
            AddBinding(m_EngineeringCount = new ValueBinding<int>(Group, "engineeringCount", 0));
            AddBinding(m_SelectedInactive = new ValueBinding<int>(Group, "selectedInactive", 0));
            AddBinding(m_Registry = new ValueBinding<string>(Group, "registry", "[]"));
            AddBinding(m_ShowLauncher = new ValueBinding<bool>(Group, "showLauncher", true));
            AddBinding(m_ShowUnifiedLauncher = new ValueBinding<bool>(Group, "showUnifiedLauncher", false));
            AddBinding(m_ShowTopLauncher = new ValueBinding<bool>(Group, "showTopLauncher", false));
            AddBinding(m_ShowDevelopmentTab = new ValueBinding<bool>(Group, "showDevelopmentTab", false));
            AddBinding(m_ShowSelectedCard = new ValueBinding<bool>(Group, "showSelectedCard", true));
            AddBinding(m_CompactWindow = new ValueBinding<bool>(Group, "compactWindow", false));
            AddBinding(m_ShowRegistry = new ValueBinding<bool>(Group, "showRegistry", true));
            AddBinding(m_AllowDevReset = new ValueBinding<bool>(Group, "allowDevReset", true));

            AddBinding(new TriggerBinding(Group, "open", LandfillManagementController.OpenWindow));
            AddBinding(new TriggerBinding(Group, "close", LandfillManagementController.CloseWindow));
            AddBinding(new TriggerBinding(Group, "minimize", LandfillManagementController.MinimizeWindow));
            AddBinding(new TriggerBinding(Group, "restore", LandfillManagementController.RestoreWindow));
            AddBinding(new TriggerBinding(Group, "toggle", LandfillManagementController.ToggleWindow));
            AddBinding(new TriggerBinding(Group, "jumpToLandfill", () =>
            {
                Entity landfill = GetSelected();
                if (m_Closure.IsLandfill(landfill)) m_SelectedInfo.Focus(landfill);
            }));
            AddBinding(new TriggerBinding<string>(Group, "jumpToRegistryLandfill", JumpToLandfill));
            AddBinding(new TriggerBinding<string>(Group, "jumpToNoticeLandfill", JumpToLandfill));
            AddBinding(new TriggerBinding<string>(Group, "retryEngineeringNotice", RetryEngineeringNotice));
            RegisterMaintenanceBindings();
            RegisterDevelopmentPropBindings();
            RegisterPreparationBindings();
            RegisterPreGradeBindings();
            AddBinding(new TriggerBinding(Group, "readNotifications", () => m_NoticeCount = 0));
            AddBinding(new TriggerBinding(Group, "clearNotifications", ClearNotices));
            AddBinding(new TriggerBinding<bool>(Group, "setNoticeAutoClear", enabled => m_AutoClearNotices = enabled));
            // Native tools may clear the game selection while Management retains its site.
            AddBinding(new TriggerBinding(Group, "testCap", () => SelectedLandfillDetectionSystem.RequestCapTest(GetSelected())));
            AddBinding(new TriggerBinding(Group, "startCapping", () => RequestSelected(LifecycleAction.Single)));
            AddBinding(new TriggerBinding(Group, "startStagedCapping", () => RequestSelected(LifecycleAction.Staged)));
            AddBinding(new TriggerBinding(Group, "startSingleCoverTest", () => RequestSelected(LifecycleAction.SingleCoverTest)));
            AddBinding(new TriggerBinding(Group, "startStagedCoverTest", () => RequestSelected(LifecycleAction.StagedCoverTest)));
            AddBinding(new TriggerBinding(Group, "markClosed", () => RequestSelected(LifecycleAction.Close)));
            AddBinding(new TriggerBinding(Group, "resetState", () => RequestSelected(LifecycleAction.Reset)));
            AddBinding(new TriggerBinding(Group, "abortCapping", () => RequestSelected(LifecycleAction.Abort)));
            AddBinding(new TriggerBinding(Group, "retryCapping", () => m_Surface.RetryCapping(GetSelected())));
            AddBinding(new TriggerBinding(Group, "closeAreaToolAndRetry", () => m_Surface.CloseAreaToolAndRetry(GetSelected())));
            AddBinding(new TriggerBinding(Group, "recoverCapping", () => RequestSelected(LifecycleAction.Recover)));
            AddBinding(new TriggerBinding(Group, "pauseCapping", () => m_Surface.ToggleCappingPause(GetSelected())));
            AddBinding(new TriggerBinding<int>(Group, "chooseCappingProps", choice => m_Surface.ChooseCappingProps(GetSelected(), choice)));
            Mod.log.Info("UI bindings registered.");
        }

        private Entity m_TimedManagementSite;

        internal void KeepTimedManagementSite(Entity site) => m_TimedManagementSite = site;

        internal void ReportTimedPreparationFailure(Entity site, string result, bool failed = true)
        {
            if (m_PhaseTarget == site) m_PhaseResult = result;
            if (failed) Notify(site, LandfillNotice.EngineeringBlocked, result);
        }

        private void RetryEngineeringNotice(string key)
        {
            if (string.IsNullOrEmpty(key) || key.Length > 48 || GameManager.instance == null ||
                GameManager.instance.gameMode != GameMode.Game || GameManager.instance.isGameLoading) return;
            Entity site = ResolveConversionLandfill(key);
            if (!m_Closure.IsLandfill(site))
            {
                m_JumpFeedback.Update("This landfill is no longer available.");
                return;
            }
            if (m_Surface.MaintenanceLocksWork || m_PendingAction.HasValue)
            {
                m_JumpFeedback.Update("Wait for the current landfill action before retrying.");
                return;
            }
            if (EntityManager.HasComponent<LandfillOutwardConstructionWork>(site))
            {
                var construction = World.GetExistingSystemManaged<LandfillPlayerOutwardConstruction>();
                m_JumpFeedback.Update(construction.CanRetryRollback(site)
                    ? construction.RetryRollback(site) : "Pre-capping is already running for this landfill.");
                return;
            }
            if (m_Surface.CanRetryCapping(site))
            {
                m_Surface.RetryCapping(site);
                m_JumpFeedback.Update("Capping check retried.");
                return;
            }
            if (m_Closure.GetPhase(site) == LandfillLifecyclePhase.Capping)
            {
                if(m_Surface.CanRetrySavedCover(site)){
                    m_JumpFeedback.Update(m_Surface.RetrySavedCover(site));
                    return;
                }
                m_JumpFeedback.Update("Capping is still waiting for the current tool or operation. " + m_Surface.CappingStatus(site));
                return;
            }
            if (m_Closure.GetPhase(site) != LandfillLifecyclePhase.Operating ||
                !LandfillPreparationSystem.IsApprovedGradingDraft(m_Preparation.ReadGradingDraft(site)))
            {
                m_JumpFeedback.Update("This site no longer has an approved Pre-capping plan ready to retry.");
                return;
            }
            m_PhaseTarget = site;
            m_PhaseResult = RequestEngineerSurveyCheck(site, fromNotice: true);
            m_JumpFeedback.Update(m_PhaseResult);
        }

        internal Entity GetSelected()
        {
            Entity selected = m_SelectedInfo != null ? m_SelectedInfo.selectedEntity : Entity.Null;
            if (selected == Entity.Null && m_ToolSystem != null)
                selected = m_ToolSystem.selected;
            // Native tool work clears its selection. Keep the same site's Management phase visible.
            if (!LandfillManagementController.IsOpen ||
                (selected != Entity.Null && selected != m_TimedManagementSite))
                m_TimedManagementSite = Entity.Null;
            if (selected == Entity.Null && m_Closure.IsLandfill(m_TimedManagementSite))
                return m_TimedManagementSite;
            return selected;
        }

        internal void BeginPreCapping() => RequestSelected(LifecycleAction.Staged);

        private void JumpToLandfill(string key)
        {
            if (GameManager.instance == null || GameManager.instance.gameMode != GameMode.Game ||
                GameManager.instance.isGameLoading || string.IsNullOrEmpty(key) || key.Length > 48) return;
            Entity landfill = ResolveConversionLandfill(key);
            if (!m_Closure.IsLandfill(landfill))
            {
                m_JumpFeedback.Update("This landfill is no longer available.");
                return;
            }
            m_JumpFeedback.Update("");
            m_SelectedInfo.Focus(landfill);
            Mod.log.Info($"CAMERA JUMP facility={landfill}");
        }

        internal void Notify(Entity landfill, LandfillNotice notice, string detail = "")
        {
            if (Mod.CurrentSettings?.IsNoticeMuted(notice) == true || m_Surface.MaintenanceLocksWork) return;
            if (notice == LandfillNotice.EngineeringBlocked) m_AnnouncedIssues.Add(landfill);
            uint frame = m_Simulation.frameIndex;
            string extra = string.IsNullOrEmpty(detail) ? "" : $",\"{System.Uri.EscapeDataString(detail)}\"";
            m_NoticeEntries.Insert(0, (frame, $"[{landfill.Index},{(int)notice},{landfill.Version}{extra}]"));
            Mod.log.Info($"NOTICE {notice} facility={landfill} frame={frame}");
            if (m_NoticeEntries.Count > 30) m_NoticeEntries.RemoveAt(30);
            m_NoticeCount = System.Math.Min(m_NoticeCount + 1, m_NoticeEntries.Count);
            RefreshNoticePayload();
        }

        private void RefreshNoticePayload()
        {
            var payload = new System.Text.StringBuilder("[");
            for (int i = 0; i < m_NoticeEntries.Count; i++)
            {
                if (i != 0) payload.Append(',');
                payload.Append(m_NoticeEntries[i].json);
            }
            m_NoticePayload = payload.Append(']').ToString();
        }

        private void ClearNotices()
        {
            m_NoticeEntries.Clear();
            m_NoticeCount = 0;
            m_NoticePayload = "[]";
        }

        private void ExpireNotices()
        {
            if (!m_AutoClearNotices) return;
            int count = m_NoticeEntries.Count;
            uint frame = m_Simulation.frameIndex;
            while (count > 0 && unchecked(frame - m_NoticeEntries[count - 1].frame) >= NoticeLifetime)
                count--;
            if (count == m_NoticeEntries.Count) return;

            m_NoticeEntries.RemoveRange(count, m_NoticeEntries.Count - count);
            m_NoticeCount = System.Math.Min(m_NoticeCount, count);
            RefreshNoticePayload();
        }

        private void RequestSelected(LifecycleAction action)
        {
            if (m_Surface.MaintenanceLocksWork || m_PendingAction.HasValue || GameManager.instance == null ||
                GameManager.instance.gameMode != GameMode.Game || GameManager.instance.isGameLoading) return;
            m_PhaseTarget = GetSelected();
            m_PendingAction = action;
        }

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            workLate=null;lateTimer?.Update("");
            m_LoadRevision++;
            m_AnnouncedIssues.Clear();
            m_EngineeringIssues.Clear();
            m_FullSites.Clear();
            m_LatestFullSites.Clear();
            m_JumpFeedback.Update("");
            ClearNotices();
            m_AutoClearNotices = false;
            LandfillManagementController.TabShortcut = "";
            ResetConversionBindings();
            ResetPlanningReference();
            ResetPreparationWork();
            m_PendingAction = null;
            m_PhaseTarget = Entity.Null;
            m_TimedManagementSite = Entity.Null;
            m_PhaseResult = "";
            m_DevPropResult.Update("");
        }

        private string ApplyAction(Entity selected, LifecycleAction action)
        {
            if (m_Surface.MaintenanceLocksWork) return "Lifecycle changes are locked while removal is underway.";
            if (selected != m_PhaseTarget || !m_Closure.IsLandfill(selected))
                return "Select the original landfill before changing its lifecycle.";
            if (EntityManager.HasComponent<LandfillOutwardConstructionWork>(selected))
            {
                var construction = World.GetExistingSystemManaged<LandfillPlayerOutwardConstruction>();
                if (action == LifecycleAction.Abort || action == LifecycleAction.Reset)
                    return construction.CanRetryRollback(selected) ? construction.RetryRollback(selected) : construction.Abort(selected);
                return "Finish or abort the active outward preparation first.";
            }
            switch (action)
            {
                case LifecycleAction.Single:
                case LifecycleAction.Staged:
                    if (action == LifecycleAction.Staged)
                    {
                        string draft = m_Preparation.ReadGradingDraft(selected);
                        if (!LandfillPreparationSystem.IsApprovedGradingDraft(draft))
                            return "Choose and approve a grading plan before beginning Pre-capping.";
                        return RequestEngineerSurveyCheck(selected);
                    }
                    m_Surface.StartCapping(selected, staged: action == LifecycleAction.Staged);
                    return "";
                case LifecycleAction.SingleCoverTest:
                case LifecycleAction.StagedCoverTest:
                    if (!DevelopmentPropsAvailable) return "";
                    m_Surface.StartCappingTest(selected, staged: action == LifecycleAction.StagedCoverTest);
                    return "";
                case LifecycleAction.Close:
                    if (m_Surface.HasCappingPlan(selected)) return "This landfill closes after the cover countdown.";
                    string closed = m_Closure.SetPhase(selected, LandfillLifecyclePhase.Closed, out bool changed);
                    if (changed) Notify(selected, LandfillNotice.CappingComplete);
                    return closed;
                case LifecycleAction.Reset:
                    return m_Surface.HasCappingPlan(selected) ? m_Surface.ResetCapping(selected)
                        : m_Closure.SetPhase(selected, LandfillLifecyclePhase.Operating);
                case LifecycleAction.Abort:
                    return m_Surface.AbortCapping(selected);
                case LifecycleAction.Recover:
                    return m_Surface.RecoverCapping(selected);
                default:
                    return "";
            }
        }

        [Preserve]
        protected override void OnUpdate()
        {
            PublishMaintenance();
            ExpireNotices();
            m_AutoClearNoticesBinding.Update(m_AutoClearNotices);
            m_Notifications.Update(m_NoticePayload);
            m_UnreadNotifications.Update(m_NoticeCount);
            m_TabShortcut.Update(LandfillManagementController.TabShortcut);
            m_Open.Update(LandfillManagementController.IsOpen);
            m_Minimized.Update(LandfillManagementController.IsMinimized);
            Setting settings = Mod.CurrentSettings;
            uint openRevision = LandfillManagementController.OpenRevision;
            if (m_ObservedManagementOpen != openRevision)
            {
                m_ObservedManagementOpen = openRevision;
                if (settings?.ReturnToSelectionToolOnOpen == true && LandfillManagementController.IsOpen &&
                    !LandfillManagementController.IsMinimized)
                    m_Surface.ReturnToSelectionToolIfIdle();
            }
            var placement = settings?.TopLaunchers ?? LandfillTopLaunchers.Neither;
            m_ShowLauncher.Update(settings?.RightLauncher ?? true);
            m_ShowUnifiedLauncher.Update(placement == LandfillTopLaunchers.UnifiedMenu || placement == LandfillTopLaunchers.Both);
            m_ShowTopLauncher.Update(placement == LandfillTopLaunchers.TopToolbar || placement == LandfillTopLaunchers.Both);
            m_ShowDevelopmentTab.Update(settings?.ShowDevelopmentTab == true);
            m_ShowSelectedCard.Update(settings == null || settings.ShowSelectedLandfillCard);
            m_CompactWindow.Update(settings != null && settings.CompactManagementWindow);
            m_ShowRegistry.Update(settings == null || settings.ShowLandfillRegistry);
            m_AllowDevReset.Update(settings != null && settings.EnableDevelopmentStateReset);

            Entity selected = GetSelected();
            PublishPreparation(selected);
            PublishPreGrade(selected);
            m_InputLevel.Update((int)LandfillWorkPolicy.CurrentInputs);
            m_CappingInputs.Update(m_Surface.CappingInputLevel(selected));
            if (m_RefreshCounter == 0 || selected != m_CappingEstimateSite)
            {
                m_CappingEstimateSite = selected;
                m_CappingEstimate.Update(m_Surface.CappingTimeEstimate(selected));
            }
            ApplyConversionRequests();
            if (m_PendingAction is LifecycleAction action)
            {
                m_PendingAction = null;
                m_PhaseResult = ApplyAction(selected, action);
                Mod.log.Info($"LIFECYCLE UI facility={m_PhaseTarget} action={action} " +
                    $"speed={m_Simulation.selectedSpeed} frame={m_Simulation.frameIndex}: {m_PhaseResult}");
            }
            bool isLandfill = m_Closure != null && m_Closure.IsLandfill(selected);
            long waste = 0, capacity = 0;
            bool hasStorage = isLandfill && m_Closure.TryReadStorage(selected, out waste, out capacity)
                && capacity > 0 && waste >= 0;
            if (!hasStorage) waste = capacity = 0;
            if (waste != m_LastWaste || capacity != m_LastCapacity)
            {
                m_LiveStorage.Update(hasStorage ? $"{waste}/{capacity}" : "");
                m_LastWaste = waste;
                m_LastCapacity = capacity;
            }
            bool full = false;
            string status = "No landfill selected";
            string phase = "Operating";
            if (isLandfill)
            {
                LandfillLifecyclePhase current = m_Closure.GetPhase(selected);
                phase = current.ToString();
                status = "";
                if (current == LandfillLifecyclePhase.Operating)
                {
                    full = hasStorage && waste >= capacity;
                    status = !hasStorage ? "Live storage unavailable" : full ? "Full landfill" : "Landfill not full";
                }
            }
            else if (selected != Entity.Null)
                status = "Selected object is not a landfill";

            m_IsLandfill.Update(isLandfill);
            m_HasSelectedBuilding.Update(isLandfill || (selected != Entity.Null && EntityManager.Exists(selected) &&
                EntityManager.HasComponent<Game.Buildings.Building>(selected) &&
                !EntityManager.HasComponent<Deleted>(selected) && !EntityManager.HasComponent<Temp>(selected)));
            m_SelectedInactive.Update(isLandfill ? (int)m_Closure.GetInactiveReason(selected) : 0);
            m_CanCap.Update(isLandfill && full && phase == "Operating");
            m_SelectedStatus.Update(status);
            m_SelectedPhase.Update(phase);
            m_EligibilityResult.Update(SelectedLandfillDetectionSystem.EligibilityResultFor(selected));
            m_PhaseActionResult.Update(m_PhaseTarget == selected ? m_PhaseResult : "");
            m_CappingStatus.Update(m_Surface.CappingStatus(selected));
            m_CappingAbortStatus.Update(m_Surface.CappingAbortStatus(selected));
            m_CappingCoverProgress.Update(m_Surface.CappingCoverProgress(selected));
            m_CappingGauges.Update(m_Surface.CappingGauges(selected));
            m_DisplayStage.Update(isLandfill ? m_Closure.GetDisplayStage(selected, out _).ToString() : "Operating");
            m_CanPauseCapping.Update(m_Surface.CanPauseCapping(selected));
            m_BackgroundCover.Update(m_Surface.WaitForTools(selected));
            m_CappingPaused.Update(m_Surface.CappingPaused(selected));
            m_CappingSlotAvailable.Update(m_Surface.CappingSlotAvailable);
            m_IntegratedCapping.Update(m_Surface.HasCappingPlan(selected));
            m_CanCloseAreaToolAndRetry.Update(m_Surface.CanCloseAreaToolAndRetry(selected));
            m_CanAbortCapping.Update(m_Surface.CanAbortCapping(selected));
            m_CanRetryCapping.Update(m_Surface.CanRetryCapping(selected));
            m_CappingTerrainReviewBlocked.Update(m_Surface.CappingTerrainReviewBlocked(selected));
            m_CanRecoverCapping.Update(m_Surface.CanRecoverCapping(selected));
            m_CappingPropDecision.Update(m_Surface.CappingPropDecision(selected));
            m_SelectedId.Update(isLandfill ? selected.Index : -1);
            m_LoadRevisionBinding.Update(m_LoadRevision);
            string landfillKey = isLandfill ? LandfillKey(selected) : "";
            m_SelectedLandfillKey.Update(landfillKey);
            PublishConversionState(isLandfill ? selected : Entity.Null, landfillKey);

            // Citywide enumeration is throttled; selection and window state update every frame.
            if (++m_RefreshCounter >= 30)
            {
                m_RefreshCounter = 0;
                if (m_Closure != null)
                {
                    m_LatestFullSites.Clear();
                    var overview = m_Closure.GetOverview(m_LatestFullSites, m_EngineeringIssues);
                    m_AnnouncedIssues.IntersectWith(m_EngineeringIssues);
                    foreach (var site in m_EngineeringIssues)
                        if (!m_AnnouncedIssues.Contains(site))
                            Notify(site, LandfillNotice.EngineeringBlocked,
                                m_Surface.CanRetryCapping(site) || m_Surface.CanRetrySavedCover(site) ? m_Surface.CappingStatus(site) : "Grading rollback needs a retry.");
                    m_EngineeringCount.Update(m_EngineeringIssues.Count);
                    foreach (Entity site in m_LatestFullSites)
                        if (!m_FullSites.Contains(site)) Notify(site, LandfillNotice.Full);
                    (m_FullSites, m_LatestFullSites) = (m_LatestFullSites, m_FullSites);
                    m_Total.Update(overview.total);
                    m_Operating.Update(overview.stages[(int)LandfillDisplayStage.Operating]);
                    m_PreCapping.Update(overview.stages[(int)LandfillDisplayStage.PreCapping]);
                    m_Capping.Update(overview.stages[(int)LandfillDisplayStage.Capping]);
                    m_Closed.Update(overview.stages[(int)LandfillDisplayStage.Closed]);
                    m_PreConversion.Update(overview.stages[(int)LandfillDisplayStage.PreConversion]);
                    m_Converting.Update(overview.stages[(int)LandfillDisplayStage.Converting]);
                    m_Converted.Update(overview.stages[(int)LandfillDisplayStage.Converted]);
                    m_ReserveConverted.Update(overview.reserve);
                    m_MeadowConverted.Update(overview.meadow);
                    m_SolarConverted.Update(overview.solar);
                    m_InactiveCount.Update(overview.inactive);
                    m_FullCount.Update(overview.full);
                    m_PreGradeCount.Update(overview.preGrade);
                    PublishPlanning(overview.free);
                    m_Registry.Update(m_Closure.GetRegistryJson(m_EngineeringIssues));
                }
            }
        }
    }
}

