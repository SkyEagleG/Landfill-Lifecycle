using System;
using System.Collections.Generic;
using Colossal.Serialization.Entities;
using Colossal.Mathematics;
using Colossal.UI.Binding;
using Game;
using Game.Areas;
using Game.Buildings;
using Game.Common;
using Game.Economy;
using Game.Prefabs;
using Game.SceneFlow;
using Game.Simulation;
using Game.Tools;
using Game.UI;
using Game.UI.InGame;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine.Scripting;

namespace LANDFILLLIFECYCLE
{
    // Independent authoring against native APIs. No third-party runtime dependency.
    // Versioned marker, not vanilla Owner: no reparenting of either area.
    public struct LandfillTestCover : IComponentData, ISerializable
    {
        public int Version;
        public Entity Facility;
        public Entity Source;
        public void Serialize<T>(T w) where T : IWriter
        { w.Write(Version); w.Write(Facility); w.Write(Source); }
        public void Deserialize<T>(T r) where T : IReader
        { r.Read(out Version); r.Read(out Facility); r.Read(out Source); }
    }

    public partial class LandfillSurfaceTool : ToolBaseSystem
    {
        internal ApplyMode Next = ApplyMode.None;
        public override string toolID => "Landfill Lifecycle Surface Test";
        public override PrefabBase GetPrefab() => null;
        public override bool TrySetPrefab(PrefabBase prefab) => false;
        internal bool NativeAllowApply => GetAllowApply();
        internal bool OriginalStillValid => !m_OriginalDeletedSystem.GetOriginalDeletedResult(0);
        public override void InitializeRaycast()
        {
            base.InitializeRaycast();
            m_ToolRaycastSystem.typeMask = Game.Common.TypeMask.None;
        }
        [Preserve]
        protected override JobHandle OnUpdate(JobHandle deps)
        {
            applyMode = Next;
            Next = ApplyMode.None;
            return deps;
        }
        [Preserve]
        protected override void OnStopRunning()
        {
            Next = ApplyMode.None;
            applyMode = ApplyMode.None;
            base.OnStopRunning();
        }
    }

    public partial class LandfillSurfacePrototype : GameSystemBase
    {
        private const string Grass = "Grass Surface 01";
        private const string Sand = "Sand Surface 01";
        private const double TopsoilDepthMetres = 0.10;
        private const double SandDepthMetres = 0.05;
        internal const int MaxCoverChildren = 64;
        private const int MaxRemovalWaitFrames = 30;
        private const double StageStartWaitSeconds = 8;
        private const uint SwapRetryTicks = CoverStageClock.TicksPerSecond;
        private const uint SwapRetryWindowTicks = 15 * CoverStageClock.TicksPerSecond;
        private const string EngineersFinalizing = "The engineers are finalizing the cap.";
        private static string EngineersRetryPrompt(string reason) =>
            $"The engineers ran into a problem at the site ({reason.TrimEnd('.')}). Would you like to send them back to work?";
        private enum Step { Idle, Activate, Preview, Commit, Clear, Removing }
        private enum SwapInterruption { Stop, Hold, RetryWhenClear, AskToContinue }
        private Step m_Step;
        private ToolSystem m_Tools;
        private SelectedInfoUISystem m_SelectedInfo;
        private LandfillSurfaceTool m_Tool;
        private PrefabSystem m_Prefabs;
        private TerrainSystem m_Terrain;
        private SimulationSystem m_Simulation;
        private EntityQuery m_Temps, m_Defs, m_Verdicts, m_Covers, m_Surfaces;
        private Entity m_Request, m_Facility, m_Source, m_Prefab, m_Def, m_Candidate;
        private int m_Command, m_Frames, m_Stable;
        private int m_RemovalWaitFrames;
        private double m_StageStartDeadline, m_NextStageStartCheck;
        private Entity m_StageStartApproval;
        private List<float3> m_Ring;
        private readonly List<Entity> m_CoverChildren = new List<Entity>();
        private readonly HashSet<Entity> m_PresentedSurfaceConflicts = new HashSet<Entity>();
        private Entity m_TileOverrideFacility;
        private Entity m_SelectionOverrideFacility;
        private int m_PlacementChoice;
        private bool m_WaitForConflictRemoval;
        private Entity m_CancelAfterPlacement;
        private Entity m_QueuedCappingReset;
        internal string PlacementConflict { get; private set; } = "";
        internal bool CanRemovePlacementConflicts { get; private set; }
        private static bool DevelopmentPlacementEnabled => Mod.CurrentSettings?.ShowDevelopmentTab == true &&
            Mod.CurrentSettings.EnableDevelopmentStateReset;

        internal bool TileOverrideEnabled(Entity facility) => DevelopmentPlacementEnabled &&
            facility != Entity.Null && m_TileOverrideFacility == facility;

        internal void ToggleTileOverride(Entity facility)
        {
            if (!DevelopmentPlacementEnabled || !FacilityData(facility, out _)) return;
            m_TileOverrideFacility = TileOverrideEnabled(facility) ? Entity.Null : facility;
        }

        internal bool SelectionOverrideEnabled(Entity facility) => DevelopmentPlacementEnabled &&
            facility != Entity.Null && facility == m_SelectionOverrideFacility;

        internal void ToggleSelectionOverride(Entity facility)
        {
            if (!DevelopmentPlacementEnabled || !FacilityData(facility, out _)) return;
            m_SelectionOverrideFacility = SelectionOverrideEnabled(facility) ? Entity.Null : facility;
            Mod.log.Info($"default tool override facility={facility} enabled={SelectionOverrideEnabled(facility)}");
        }

        internal void ChoosePlacementConflict(Entity facility, int choice)
        {
            if (DevelopmentPlacementEnabled && m_Step == Step.Preview && facility == m_Facility &&
                PlacementConflict.Length != 0 && choice >= 1 && choice <= 3 &&
                (choice != 1 || CanRemovePlacementConflicts))
                m_PlacementChoice = choice;
        }

        private void ClearPlacementChoice()
        {
            PlacementConflict = "";
            CanRemovePlacementConflicts = false;
            m_PresentedSurfaceConflicts.Clear();
            m_PlacementChoice = 0;
        }
        private string m_EndMessage;
        private readonly CoverStageClock m_StageClock = new CoverStageClock();
        private readonly CoverStageClock m_RetryClock = new CoverStageClock();
        private Entity m_TimedFacility, m_TimedCover, m_ReplacingCover, m_MaterialsFacility;
        private uint m_LastSwapCheck;
        private uint m_SwapRetryFrame;
        private int m_SwapAttempts;
        private bool m_SwapRetryPending;
        private bool m_RetryWindowActive, m_AwaitingRetryApproval;
        private bool m_StartTimedStage, m_CanRestoreOriginal;
        private string m_TimedMessage = "No staged cover running.";
        private string m_MaterialsEstimate;
        public string Status { get; private set; } = "Select a landfill on a disposable save.";
        public bool Busy => m_Step != Step.Idle || m_Command != 0;
        public bool HasTimedStage => m_TimedCover != Entity.Null;
        public bool SwapPaused => HasTimedStage && m_StageClock.Paused;
        public bool CanPauseSwap => HasTimedStage && !m_AwaitingRetryApproval && (m_ReplacingCover == Entity.Null || m_Step != Step.Commit);
        public bool CanContinueSwap => HasTimedStage && m_AwaitingRetryApproval && !Busy;
        private bool SwapWaitingForTool => HasTimedStage && !Busy && !SwapPaused &&
            m_StageClock.RemainingTicks == 0 && !IsToolQueueClear(m_TimedFacility);
        public bool CanContinueStageStart(Entity selected) =>
            !Busy && !HasTimedStage && selected != Entity.Null && selected == m_StageStartApproval;
        public string TimedStatus => !HasTimedStage ? m_TimedMessage :
            m_AwaitingRetryApproval ? m_TimedMessage :
            m_ReplacingCover != Entity.Null && m_Step == Step.Commit ? EngineersFinalizing :
            SwapPaused ? $"Swap paused · {m_StageClock.RemainingSeconds} simulated s remaining." :
            m_StageClock.RemainingTicks > 0 ? $"{LastPlacedLabel} placed · {NextCoverLabel} in {m_StageClock.RemainingSeconds} simulated s." :
            m_TimedMessage;
        public string MaterialsEstimate(Entity facility)
        {
            if (facility == Entity.Null) return "";
            if (TryReadPreparedCoverEstimate(facility, out string prepared)) return prepared;
            if (facility == m_CappingFacility) return m_CappingMaterialsEstimate;
            return facility == m_MaterialsFacility ? m_MaterialsEstimate : "";
        }
        internal bool HasStagedCoverFor(Entity facility) => HasTimedStage && m_TimedFacility == facility;
        private EntityManager EM => EntityManager;
        private bool Exists(Entity e) => e != Entity.Null && EM.Exists(e) && !EM.HasComponent<Deleted>(e);
        private bool Live(Entity e) => Exists(e) && !EM.HasComponent<Temp>(e);
        private static bool InGame => GameManager.instance != null &&
            GameManager.instance.gameMode == GameMode.Game && !GameManager.instance.isGameLoading;
        private bool RequireQuiet(string action, bool waitForAreaCreation = false, Entity cappingSite = default)
        {
            var activeTool = m_Tools.activeTool;
            bool defaultTool = activeTool is DefaultToolSystem;
            bool toolAllowed = defaultTool || SelectionOverrideEnabled(cappingSite);
            ApplyMode applyMode = m_Tools.applyMode;
            int tempCount = m_Temps.CalculateEntityCountWithoutFiltering();
            int blockingCount = CountForeignDefinitions(allowActiveSelections: true,
                out int definitionCount, out int selectionCount, out int completedAreaCount,
                out int completedOwnedAreaCount, out int activeAreaCount);
            bool idleTool = toolAllowed && applyMode != ApplyMode.Apply && tempCount == 0 &&
                (cappingSite == Entity.Null || m_Verdicts.IsEmptyIgnoreFilter);
            bool allowed = idleTool && blockingCount == 0;
            bool waiting = waitForAreaCreation && idleTool && blockingCount != 0 && blockingCount == activeAreaCount &&
                m_RemovalWaitFrames < MaxRemovalWaitFrames;
            if (!waiting || m_RemovalWaitFrames == 0)
                Mod.log.Info($"TOOL CHECK action={action} facility={m_Request} " +
                    $"activeTool={activeTool?.GetType().FullName ?? "none"} defaultTool={defaultTool} " +
                    $"applyMode={applyMode} pendingTemps={tempCount} pendingDefinitions={definitionCount} " +
                    $"selectionDefinitions={selectionCount} completedAreaDefinitions={completedAreaCount} " +
                    $"completedOwnedAreaDefinitions={completedOwnedAreaCount} " +
                    $"activeAreaDefinitions={activeAreaCount} blockingDefinitions={blockingCount} allowed={allowed} waiting={waiting}");

            if (allowed) return true;
            if (waiting)
            {
                if (m_RemovalWaitFrames++ == 0) SetStatus("Waiting briefly for the game to finish creating areas.");
                return false;
            }

            LogPendingEntities(m_Temps, tempCount, "Temp");
            LogPendingEntities(m_Defs, definitionCount, "CreationDefinition");
            throw new InvalidOperationException(PendingToolReason(cappingSite));
        }

        private static bool IsSelectionOnly(CreationDefinition definition) =>
            definition.m_Flags == CreationFlags.Select && definition.m_Original != Entity.Null &&
            definition.m_Prefab == Entity.Null && definition.m_SubPrefab == Entity.Null &&
            definition.m_Owner == Entity.Null && definition.m_Attached == Entity.Null;

        // The native area generator consumes these records only while Updated is present.
        // An owned record is still a pure creation if it has no original or attachment.
        // The owner reference does not make an already-consumed record actionable again.
        private bool IsPermanentAreaCreation(Entity entity, CreationDefinition definition) =>
            definition.m_Flags == CreationFlags.Permanent && definition.m_Original == Entity.Null &&
            definition.m_Attached == Entity.Null && definition.m_SubPrefab == Entity.Null &&
            EM.HasBuffer<Node>(entity) &&
            !EM.HasComponent<ObjectDefinition>(entity) && !EM.HasComponent<NetCourse>(entity) &&
            Exists(definition.m_Prefab) && EM.HasComponent<AreaData>(definition.m_Prefab) &&
            EM.GetComponentData<AreaData>(definition.m_Prefab).m_Archetype.Valid;

        private bool IsConsumedDefinition(CreationDefinition definition)
        {
            if (definition.m_Attached != Entity.Null || definition.m_SubPrefab != Entity.Null)
                return false;
            if (definition.m_Flags == CreationFlags.Permanent)
                return definition.m_Original == Entity.Null;
            return definition.m_Flags == CreationFlags.Relocate && Live(definition.m_Original) &&
                EM.HasComponent<Storage>(definition.m_Original) &&
                definition.m_Owner != Entity.Null && OwnerOf(definition.m_Original) == definition.m_Owner &&
                FacilityData(definition.m_Owner, out _);
        }

        private string PendingToolReason(Entity cappingSite = default)
        {
            var reasons = new List<string>();
            if (m_Tools.activeTool != m_Tool && m_Tools.activeTool is not DefaultToolSystem &&
                !SelectionOverrideEnabled(cappingSite))
                reasons.Add($"the {m_Tools.activeTool?.GetType().Name ?? "current"} tool is selected; switch to the default selection tool or enable the Development override");
            if (m_Tools.applyMode == ApplyMode.Apply)
                reasons.Add("the game is applying an edit");
            int previews = m_Temps.CalculateEntityCountWithoutFiltering();
            if (previews != 0) reasons.Add($"{previews} temporary editing preview(s) did not clear");

            using var definitions = m_Defs.ToEntityArray(Allocator.Temp);
            var edits = new List<string>();
            int editCount = 0;
            foreach (Entity entity in definitions)
            {
                if (entity == m_Def) continue;
                var definition = EM.GetComponentData<CreationDefinition>(entity);
                if (IsSelectionOnly(definition) ||
                    (!EM.HasComponent<Updated>(entity) &&
                        (IsPermanentAreaCreation(entity, definition) || IsConsumedDefinition(definition))))
                    continue;
                editCount++;
                if (edits.Count == 4) continue;
                string prefab = Exists(definition.m_Prefab) &&
                    m_Prefabs.TryGetPrefab<PrefabBase>(definition.m_Prefab, out var asset)
                    ? asset.name : "unknown prefab";
                edits.Add($"{definition.m_Flags} #{entity.Index} for {prefab}");
            }
            if (editCount > 0)
                reasons.Add($"{editCount} pending edit(s): {string.Join(", ", edits)}{(editCount > edits.Count ? ", and more" : "")}");
            if (!m_Verdicts.IsEmptyIgnoreFilter) reasons.Add(PreviewValidationMessage().TrimEnd('.'));
            return reasons.Count == 0 ? "the placement retry window expired" : string.Join(" | ", reasons);
        }

        private int CountForeignDefinitions(bool allowActiveSelections, out int total, out int selections,
            out int completedAreas, out int completedOwnedAreas, out int activeAreas, Entity ignore = default)
        {
            total = m_Defs.CalculateEntityCountWithoutFiltering();
            selections = completedAreas = completedOwnedAreas = activeAreas = 0;
            if (total == 0) return 0;

            int blocking = 0;
            using var definitions = m_Defs.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in definitions)
            {
                if (entity == m_Def || entity == ignore) continue;
                var definition = EM.GetComponentData<CreationDefinition>(entity);
                bool updated = EM.HasComponent<Updated>(entity);
                if (IsPermanentAreaCreation(entity, definition))
                {
                    if (!updated)
                    {
                        completedAreas++;
                        if (definition.m_Owner != Entity.Null) completedOwnedAreas++;
                        continue;
                    }
                    // Only the existing ownerless case is eligible for a short removal wait.
                    // Active owned creations block immediately, like other edits.
                    if (definition.m_Owner == Entity.Null) activeAreas++;
                }
                if (IsSelectionOnly(definition))
                {
                    selections++;
                    // Once the test takes tool control, pending selections can still spawn
                    // temporary entities. Only definitions already processed by the game pass.
                    if (allowActiveSelections || !updated) continue;
                }
                // Native generation consumes Updated definitions. Keep the independent
                // Temp and verdict gates, and do not edit these leftover definitions.
                if (!updated && IsConsumedDefinition(definition)) continue;
                blocking++;
            }
            return blocking;
        }

        private void LogPendingEntities(EntityQuery query, int count, string kind)
        {
            const int maxScan = 256;
            const int maxSamples = 4;
            if (count == 0 || count > maxScan) return;

            using var entities = query.ToEntityArray(Allocator.Temp);
            int sampled = 0;
            foreach (Entity entity in entities)
            {
                if (sampled >= maxSamples) break;
                if (kind == "Temp")
                {
                    var temp = EM.GetComponentData<Temp>(entity);
                    Mod.log.Info($"TOOL PENDING kind={kind} entity={entity} original={temp.m_Original} flags={temp.m_Flags}");
                }
                else
                {
                    var definition = EM.GetComponentData<CreationDefinition>(entity);
                    bool updated = EM.HasComponent<Updated>(entity);
                    bool pureArea = IsPermanentAreaCreation(entity, definition);
                    if (IsSelectionOnly(definition) || (pureArea && !updated)) continue;
                    Mod.log.Info($"TOOL PENDING kind={kind} entity={entity} prefab={definition.m_Prefab} original={definition.m_Original} " +
                        $"flags={definition.m_Flags} updated={updated} owner={definition.m_Owner} attached={definition.m_Attached} " +
                        $"subPrefab={definition.m_SubPrefab} hasAreaNodes={EM.HasBuffer<Node>(entity)} pureAreaCreation={pureArea}");
                }
                sampled++;
            }
        }

        [Preserve]
        protected override void OnCreate()
        {
            base.OnCreate();
            m_Tools = World.GetOrCreateSystemManaged<ToolSystem>();
            m_SelectedInfo = World.GetOrCreateSystemManaged<SelectedInfoUISystem>();
            m_Tool = World.GetOrCreateSystemManaged<LandfillSurfaceTool>();
            m_Prefabs = World.GetOrCreateSystemManaged<PrefabSystem>();
            m_Terrain = World.GetOrCreateSystemManaged<TerrainSystem>();
            m_Simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            m_Closure = World.GetOrCreateSystemManaged<LandfillClosureSystem>();
            m_Temps = GetEntityQuery(ComponentType.ReadOnly<Temp>(), ComponentType.Exclude<Deleted>());
            m_Defs = GetEntityQuery(ComponentType.ReadOnly<CreationDefinition>(), ComponentType.Exclude<Deleted>());
            m_Verdicts = GetEntityQuery(new EntityQueryDesc {
                Any = new[] { ComponentType.ReadOnly<Error>(), ComponentType.ReadOnly<Warning>(), ComponentType.ReadOnly<Override>() },
                None = new[] { ComponentType.ReadOnly<Deleted>() } });
            InitializeMaintenance();
            m_CoverPrefabs = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<PrefabData>(), ComponentType.ReadOnly<SurfaceData>(),
                    ComponentType.ReadOnly<AreaGeometryData>() },
                Options = EntityQueryOptions.IncludePrefab
            });
            m_Covers = GetEntityQuery(ComponentType.ReadOnly<LandfillTestCover>(), ComponentType.Exclude<Deleted>());
            m_SavedCappingProgress = GetEntityQuery(ComponentType.ReadOnly<LandfillCappingProgress>(),
                ComponentType.ReadOnly<LandfillCappingPlan>(), ComponentType.Exclude<Deleted>());
            m_Surfaces = GetEntityQuery(ComponentType.ReadOnly<Game.Areas.Area>(), ComponentType.ReadOnly<SurfaceLayerData>(),
                ComponentType.ReadOnly<PrefabRef>(), ComponentType.Exclude<Temp>(), ComponentType.Exclude<Deleted>());
        }

        private bool m_RefreshLoadedGradedCovers;

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            m_RefreshLoadedGradedCovers = false;
            m_RestoreLoadedCapping = false;
            ResetMaintenance();
            ResetCappingRuntime();
            m_TileOverrideFacility = Entity.Null;
            m_SelectionOverrideFacility = Entity.Null;
            ClearPlacementChoice();
            m_WaitForConflictRemoval = false;
            m_CancelAfterPlacement = Entity.Null;
            m_QueuedCappingReset = Entity.Null;
            m_Command = 0; m_RemovalWaitFrames = 0; m_Step = Step.Idle;
            m_StageStartApproval = Entity.Null;
            m_Def = m_Candidate = m_Request = m_Facility = m_Source = m_Prefab = Entity.Null;
            StopLateSwap("City changed.");
            m_TimedCover = m_TimedFacility = m_ReplacingCover = m_MaterialsFacility = Entity.Null;
            m_SwapAttempts = 0;
            m_SwapRetryPending = m_RetryWindowActive = m_AwaitingRetryApproval = false;
            m_StartTimedStage = m_CanRestoreOriginal = false;
            m_TimedMessage = "No staged cover running.";
            m_MaterialsEstimate = "";
            m_Ring = null; m_CoverChildren.Clear(); if (m_Tool != null) m_Tool.Next = ApplyMode.None;
            Status = "Surface test idle. Saved markers must be verified before reuse.";
        }

        protected override void OnGameLoadingComplete(Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);
            m_RefreshLoadedGradedCovers = purpose == Purpose.LoadGame && mode == GameMode.Game;
            m_RestoreLoadedCapping = m_RefreshLoadedGradedCovers;
        }

        private void RefreshLoadedGradedCovers()
        {
            if (!m_RefreshLoadedGradedCovers || m_Step != Step.Idle) return;
            var terrain = m_Terrain.GetHeightData(waitForPending: true);
            if (!terrain.isCreated) return;
            m_RefreshLoadedGradedCovers = false;
            LateWorkStage(Entity.Null,4);
            using(var query=EM.CreateEntityQuery(ComponentType.ReadOnly<LateParkPending>()))
            using(var pending=query.ToEntityArray(Allocator.Temp))
                foreach(var site in pending){
                    try{
                        LateWorkStage(site,5);
                        if(PendingDirt(site)==Entity.Null)
                            World.GetExistingSystemManaged<LandfillPreparationSystem>().PublishLatePark(site);
                    }catch(Exception ex){Mod.log.Warn("LATE_PARK recovery "+ex.Message);}
                }

            using var covers = m_Covers.ToEntityArray(Allocator.Temp);
            var activeLayers = new Dictionary<Entity, Entity>();
            foreach (Entity cover in covers)
            {
                var tag = EM.GetComponentData<LandfillTestCover>(cover);
                if (!Live(cover) || !EM.HasBuffer<LandfillOutwardGradeCell>(tag.Facility) ||
                    !HasCappingPlan(tag.Facility) || EM.HasComponent<Hidden>(cover))
                    continue;
                var phase = m_Closure.GetPhase(tag.Facility);
                if (phase != LandfillLifecyclePhase.Capping && phase != LandfillLifecyclePhase.Closed) continue;
                try
                {
                    ReadOwnedCover(cover);
                    if(PendingDirt(tag.Facility)!=Entity.Null)RecoverLateGrass(tag.Facility);
                    if(EM.HasBuffer<LandfillJoinedPoint>(cover)) HideJoinedPieces(tag.Facility,true);
                    if(phase==LandfillLifecyclePhase.Closed && !activeLayers.ContainsKey(tag.Facility))
                    {
                        var railArea=Source(tag.Facility);
                        int railId=EM.HasComponent<ParkFenceChoice>(railArea)?EM.GetComponentData<ParkFenceChoice>(railArea).Id:
                            EM.HasComponent<ParkLowRail>(railArea)?8:9;
                        var wood=ResolveParkFence(railId);
                        if(IsTemplateFence(railId)) ApplyParkStyle(tag.Facility,railId==101?0:1);
                        else if(wood!=Entity.Null) SetClosureRail(Source(tag.Facility),wood);
                    }
                    // Native area geometry and rendering both consume Updated. Rebuild their
                    // transient triangle heights and render bounds using the loaded terrain.
                    if (!EM.HasComponent<Updated>(cover)) EM.AddComponent<Updated>(cover);
                    activeLayers.Add(tag.Facility, EM.GetComponentData<PrefabRef>(cover).m_Prefab);
                    Mod.log.Info($"GRADED_COVER_RELOAD_REFRESH facility={tag.Facility} cover={cover} phase={phase}");
                }
                catch (InvalidOperationException error)
                {
                    Mod.log.Warn($"Graded cover reload refresh skipped: {error.Message}");
                }
            }
            if (activeLayers.Count > 0) RefreshLoadedExteriorCovers(activeLayers);
        }

        public void Queue(Entity selected, int command)
        {
            if (!InGame || MaintenanceLocksWork || Busy || selected == Entity.Null || command < 1 || command > 4) return;
            if ((command == 1 || command == 2 || command == 4) && !CanUseStandaloneCoverControls(selected)) return;
            if (command == 4 && HasTimedStage) { SetStatus("One staged cover can run at a time."); return; }
            if (command == 4) { QueueCoverStart(selected); return; }
            m_Request = selected; m_Command = command;
            SetStatus("Request queued.");
        }

        internal void ContinueStageStart(Entity selected)
        {
            if (InGame && CanContinueStageStart(selected) &&
                (selected == m_CappingFacility || Mod.CurrentSettings?.EnableDevelopmentStateReset == true)) QueueCoverStart(selected);
        }

        private void QueueCoverStart(Entity selected)
        {
            m_Request = selected;
            m_Command = 4;
            m_StageStartApproval = Entity.Null;
            m_BackgroundDeadline=0;
            m_StageStartDeadline = UnityEngine.Time.realtimeSinceStartupAsDouble + ToolAllowance(selected);
            m_NextStageStartCheck = 0;
            m_TimedMessage = $"{FirstCoverLabel} requested · checking the editing queue.";
        }

        private void SetStatus(string s) { Status = s; Mod.log.Info("SURFACE: " + s); }
        private void Require(bool ok, string why) { if (!ok) throw new InvalidOperationException(why); }
        private void Move(Step step) { m_Step = step; m_Frames = 0; }
        private void DeleteDefinition()
        {
            if (Exists(m_Def)) EM.AddComponent<Deleted>(m_Def);
            m_Def = Entity.Null;
        }
        private void Release()
        {
            ClearPlacementChoice();
            m_WaitForConflictRemoval = false;
            if (m_VisualRepairSite != Entity.Null)
            {
                VisualReport = $"Restoration stopped on landfill {m_VisualRepairSite.Index}. {m_EndMessage}";
                m_VisualRepairSite = Entity.Null;
                m_VisualRepairs.Clear();
            }
            m_Tool.Next = ApplyMode.None;
            if (m_Tools.activeTool == m_Tool) m_Tools.activeTool = World.GetOrCreateSystemManaged<DefaultToolSystem>();
            m_Step = Step.Idle; m_Command = 0; m_RemovalWaitFrames = 0;
            m_Ring = null; m_CoverChildren.Clear(); m_Def = m_Candidate = Entity.Null;
            m_ReplacingCover = Entity.Null;
            m_StartTimedStage = m_CanRestoreOriginal = false;
            m_CappingCancellation = CappingCancellation.None;
        }
        private bool NoCompetingDefinitions() =>
            CountForeignDefinitions(allowActiveSelections: false, out _, out _, out _, out _, out _) == 0;

        internal bool NoCompetingTimedDefinitions(Entity own, bool allowActiveSelections) =>
            CountForeignDefinitions(allowActiveSelections, out _, out _, out _, out _, out _, own) == 0;

        internal bool ReturnToSelectionToolIfIdle(bool queuedCover = false)
        {
            var activeTool = m_Tools.activeTool;
            if (!InGame || activeTool == null) return false;
            if (WaitForTools(m_CappingFacility) && !(activeTool is DefaultToolSystem))return false;
            if (activeTool is DefaultToolSystem) return true;
            if ((Busy && !(queuedCover && m_Command == 4 && m_Step == Step.Idle)) || activeTool == m_Tool || m_Tools.applyMode == ApplyMode.Apply ||
                !m_Temps.IsEmptyIgnoreFilter || !m_Verdicts.IsEmptyIgnoreFilter || !NoCompetingDefinitions())
            {
                Mod.log.Info($"kept {activeTool.GetType().Name} because an edit or preview is active.");
                return false;
            }

            if(activeTool is NetToolSystem)
            {
                // Clearing only activeTool leaves the selected road in the palette.
                // Let the native toolbar clear the menu, category and asset together.
                var toolbar=World.GetExistingSystemManaged<Game.UI.InGame.ToolbarUISystem>();
                if(toolbar!=null && (toolbar.hasActiveSelection || toolbar.hasActiveCategorySelection))
                {
                    toolbar.ClearAssetSelection();
                    Mod.log.Info($"NETWORK_PALETTE cleared selection={toolbar.hasActiveSelection} category={toolbar.hasActiveCategorySelection}");
                }
                if(m_Tools.activeTool!=activeTool && !(m_Tools.activeTool is DefaultToolSystem))return false;
            }
            if(!(m_Tools.activeTool is DefaultToolSystem))
                m_Tools.activeTool = World.GetOrCreateSystemManaged<DefaultToolSystem>();
            Mod.log.Info($"switched from {activeTool.GetType().Name} to the selection tool.");
            return true;
        }

        // Only switch tools at a due cover boundary. Never discard a pending edit.
        internal bool CoverToolReady(Entity facility)
        {
            if(WaitForTools(facility) && !(m_Tools.activeTool is DefaultToolSystem))return false;
            if (m_Tools.activeTool is NetToolSystem)
            {
                // Roads reports Clear with the pointer over the toolbar and no preview.
                if ((m_Tools.applyMode == ApplyMode.None || m_Tools.applyMode == ApplyMode.Clear) &&
                    m_Temps.IsEmptyIgnoreFilter &&
                    m_Verdicts.IsEmptyIgnoreFilter && NoCompetingDefinitions())
                    ReturnToSelectionToolIfIdle(queuedCover: true);
                return false; // let the previous tool release its definitions first
            }
            return IsToolQueueClear(facility);
        }

        private bool IsToolQueueClear(Entity cappingSite = default) =>
            (m_Tools.activeTool is DefaultToolSystem || SelectionOverrideEnabled(cappingSite)) &&
            m_Tools.applyMode != ApplyMode.Apply &&
            m_Temps.IsEmptyIgnoreFilter && m_Verdicts.IsEmptyIgnoreFilter &&
            CountForeignDefinitions(true, out _, out _, out _, out _, out _) == 0;
        private bool FindSurface(string name, out Entity p)
        {
            p = Entity.Null;
            return m_Prefabs.TryGetPrefab(new PrefabID(nameof(SurfacePrefab), name), out var prefab) &&
                prefab != null && m_Prefabs.TryGetEntity(prefab, out p) && Live(p) &&
                SupportedSurface(p);
        }
        private bool FacilityData(Entity e, out GarbageFacilityData data)
        {
            data = default;
            if (!Live(e) || !EM.HasComponent<Building>(e) || !EM.HasComponent<Game.Buildings.GarbageFacility>(e) ||
                !EM.HasComponent<PrefabRef>(e)) return false;
            var p = EM.GetComponentData<PrefabRef>(e).m_Prefab;
            if (!Live(p) || !EM.HasComponent<GarbageFacilityData>(p)) return false;
            data = EM.GetComponentData<GarbageFacilityData>(p);
            return data.m_LongTermStorage;
        }
        // Reusable asset-independent inventory read. No cached capacity or assumed units.
        private void Inventory(Entity facility)
        {
            Require(FacilityData(facility, out var d), "Select a live landfill.");
            var combined = d;
            if (EM.HasBuffer<InstalledUpgrade>(facility))
            {
                var pr = GetComponentLookup<PrefabRef>(true);
                var gd = GetComponentLookup<GarbageFacilityData>(true);
                UpgradeUtils.CombineStats(ref combined, EM.GetBuffer<InstalledUpgrade>(facility, true), ref pr, ref gd);
            }
            bool complete = EM.HasBuffer<Resources>(facility) && EM.HasBuffer<Game.Areas.SubArea>(facility);
            long building = EM.HasBuffer<Resources>(facility) ? EconomyUtils.GetResources(Resource.Garbage,
                EM.GetBuffer<Resources>(facility, true)) : 0;
            long area = 0, cap = 0;
            var seen = new HashSet<Entity>();
            if (EM.HasBuffer<Game.Areas.SubArea>(facility))
            {
                var refs = EM.GetBuffer<Game.Areas.SubArea>(facility, true);
                if (refs.Length > 4096) complete = false;
                for (int i = 0; i < Math.Min(refs.Length, 4096); i++)
                {
                    Entity a = refs[i].m_Area;
                    if (!seen.Add(a)) continue;
                    if (!Live(a)) { complete = false; continue; }
                    if (!EM.HasComponent<Storage>(a)) continue;
                    if (!EM.HasComponent<Owner>(a) || EM.GetComponentData<Owner>(a).m_Owner != facility ||
                        !EM.HasComponent<Game.Areas.Geometry>(a) || !EM.HasComponent<PrefabRef>(a)) { complete = false; continue; }
                    var p = EM.GetComponentData<PrefabRef>(a).m_Prefab;
                    if (!Live(p) || !EM.HasComponent<StorageAreaData>(p)) { complete = false; continue; }
                    var sd = EM.GetComponentData<StorageAreaData>(p);
                    if ((sd.m_Resources & Resource.Garbage) == 0) continue;
                    if (sd.m_Resources != Resource.Garbage) { complete = false; continue; }
                    cap += Game.Areas.AreaUtils.CalculateStorageCapacity(EM.GetComponentData<Game.Areas.Geometry>(a), sd);
                    area += EM.GetComponentData<Storage>(a).m_Amount;
                }
            }
            var rate = EM.GetComponentData<Game.Buildings.GarbageFacility>(facility).m_ProcessingRate;
            Mod.log.Info($"INVENTORY facility={facility} baseCapacity={d.m_GarbageCapacity} upgradedCapacity={combined.m_GarbageCapacity} " +
                $"directAreaCapacity={cap} buildingWaste={building} directAreaWaste={area} processingCapacity={combined.m_ProcessingSpeed} runtimeRate={rate} " +
                $"directTotalCapacity={(complete ? (combined.m_GarbageCapacity + cap).ToString() : "unknown")} " +
                $"directTotalWaste={(complete ? (building + area).ToString() : "unknown")} rawGameUnits; direct scope only; no vehicle or nested upgrade inventory");
        }

        private bool TryInventory(Entity facility)
        {
            try { Inventory(facility); return true; }
            catch (Exception ex) { Mod.log.Warn("INVENTORY INCOMPLETE: " + ex.Message); return false; }
        }

        private Entity Source(Entity f)
        {
            Require(FacilityData(f, out _), "Select a live landfill.");
            Require(EM.HasBuffer<Game.Areas.SubArea>(f), "No direct storage area.");
            var refs = EM.GetBuffer<Game.Areas.SubArea>(f, true);
            Require(refs.Length <= 128, "Subarea limit exceeded.");
            Entity result = Entity.Null;
            var seen = new HashSet<Entity>();
            foreach (var r in refs)
            {
                Entity a = r.m_Area;
                if (!seen.Add(a)) continue;
                Require(Live(a), "Unresolved subarea.");
                if (!EM.HasComponent<Storage>(a)) continue;
                Require(EM.HasComponent<Owner>(a) && EM.GetComponentData<Owner>(a).m_Owner == f && EM.HasComponent<PrefabRef>(a), "Ambiguous storage ownership.");
                Entity p = EM.GetComponentData<PrefabRef>(a).m_Prefab;
                Require(Live(p) && EM.HasComponent<StorageAreaData>(p), "Unknown storage prefab.");
                var resources = EM.GetComponentData<StorageAreaData>(p).m_Resources;
                if ((resources & Resource.Garbage) == 0) continue;
                Require(resources == Resource.Garbage && result == Entity.Null, "Multiple or mixed garbage areas: test blocked.");
                result = a;
            }
            Require(result != Entity.Null, "No directly owned garbage area.");
            return result;
        }

        internal float ConversionArea(Entity facility)
        {
            try
            {
                Entity area = Source(facility);
                if (!EM.HasComponent<Game.Areas.Geometry>(area)) return 0;
                float surface = EM.GetComponentData<Game.Areas.Geometry>(area).m_SurfaceArea;
                return math.isfinite(surface) && surface > 0 ? surface : 0;
            }
            catch (InvalidOperationException)
            {
                return 0;
            }
        }

        internal int ReadGarbageAreaCapacity(Entity facility)
        {
            try
            {
                Entity area = Source(facility);
                Entity prefab = EM.GetComponentData<PrefabRef>(area).m_Prefab;
                return EM.GetComponentData<StorageAreaData>(prefab).m_Capacity;
            }
            catch (InvalidOperationException)
            {
                return 0;
            }
        }
        private List<float3> Ring(Entity area)
        {
            Require(EM.HasBuffer<Node>(area), "Missing area nodes.");
            var nodes = EM.GetBuffer<Node>(area, true);
            Require(nodes.Length >= 3 && nodes.Length <= 257, "Node count outside prototype bounds.");
            var p = new List<float3>(nodes.Length);
            foreach (var n in nodes) p.Add(n.m_Position);
            if (p.Count > 3 && math.all(p[0] == p[p.Count - 1])) p.RemoveAt(p.Count - 1);
            return p;
        }
        private static double Cross(float3 a, float3 b, float3 c) =>
            ((double)b.x - a.x) * ((double)c.z - a.z) - ((double)b.z - a.z) * ((double)c.x - a.x);
        private static bool OnEdge(float3 a, float3 b, float3 p) =>
            p.x >= Math.Min(a.x,b.x) - 1e-6 && p.x <= Math.Max(a.x,b.x) + 1e-6 &&
            p.z >= Math.Min(a.z,b.z) - 1e-6 && p.z <= Math.Max(a.z,b.z) + 1e-6;
        private static bool Intersect(float3 a, float3 b, float3 c, float3 d)
        {
            double x = Cross(a,b,c), y = Cross(a,b,d), z = Cross(c,d,a), w = Cross(c,d,b);
            return (((x > 1e-6 && y < -1e-6) || (x < -1e-6 && y > 1e-6)) &&
                    ((z > 1e-6 && w < -1e-6) || (z < -1e-6 && w > 1e-6))) ||
                (Math.Abs(x) <= 1e-6 && OnEdge(a,b,c)) || (Math.Abs(y) <= 1e-6 && OnEdge(a,b,d)) ||
                (Math.Abs(z) <= 1e-6 && OnEdge(c,d,a)) || (Math.Abs(w) <= 1e-6 && OnEdge(c,d,b));
        }
        private double Validate(List<float3> p, Entity prefab)
        {
            int n = p.Count; double twice = 0;
            Require(n >= 3 && n <= 256, "Invalid node count.");
            float min = math.max(0.5f, EM.GetComponentData<AreaGeometryData>(prefab).m_SnapDistance * 0.5f + 0.05f);
            Require(math.isfinite(min), "Invalid prefab spacing.");
            for (int i = 0; i < n; i++) Require(math.all(math.isfinite(p[i])), "Nonfinite node.");
            for (int i = 0; i < n; i++)
            {
                var a = p[i]; var b = p[(i + 1) % n]; var prev = p[(i+n-1)%n];
                Require(math.distancesq(a.xz,b.xz) >= min*min, "Edge below spacing threshold.");
                Require(Math.Abs(Cross(prev,a,b)) > 1e-6 || math.dot(prev.xz-a.xz,b.xz-a.xz) <= 0, "Adjacent overlapping edges.");
                twice += Cross(p[0],a,b);
                for (int j = i+2; j < n; j++)
                    if (!(i == 0 && j == n-1)) Require(!Intersect(a,b,p[j],p[(j+1)%n]), "Self-intersecting or touching ring.");
            }
            Require(Math.Abs(twice) >= 2, "Projected area below 1 square metre.");
            return Math.Abs(twice) * 0.5;
        }
        private bool Matches(Entity e, List<float3> p)
        {
            if (p == null || !EM.HasBuffer<Node>(e)) return false;
            if(EM.HasBuffer<LandfillJoinedPoint>(e)) return JoinedMatches(e,p);
            var b = EM.GetBuffer<Node>(e, true);
            int n = b.Length;
            if (n > 3 && math.all(b[0].m_Position == b[n-1].m_Position)) n--;
            if (n != p.Count) return false;
            for (int k = 0; k < n; k++)
                if (!math.all(math.isfinite(b[k].m_Position)) || !math.all(math.isfinite(p[k]))) return false;
            for (int i = 0; i < n; i++)
            {
                if (math.distancesq(b[i].m_Position.xz,p[0].xz) > 0.0001f) continue;
                bool forward = true, reverse = true;
                for (int j = 0; j < n; j++)
                {
                    forward &= math.distancesq(b[(i+j)%n].m_Position.xz,p[j].xz) <= 0.0001f;
                    reverse &= math.distancesq(b[(i-j+n)%n].m_Position.xz,p[j].xz) <= 0.0001f;
                }
                if (forward || reverse) return true;
            }
            return false;
        }
        private bool IsCover(Entity e, Entity prefab)
        {
            return prefab != Entity.Null && Exists(e) && EM.HasComponent<Game.Areas.Area>(e) && EM.HasComponent<PrefabRef>(e) &&
                EM.GetComponentData<PrefabRef>(e).m_Prefab == prefab && !EM.HasComponent<Owner>(e) &&
                !EM.HasComponent<Storage>(e) && EM.HasComponent<SurfaceLayerData>(e) &&
                EM.GetComponentData<SurfaceLayerData>(e).m_Layer == SurfaceLayer.Above;
        }
        private bool IsOurTemp(Entity e)
        {
            if (!IsCover(e, m_Prefab) || HasOtherSubElements(e) || !EM.HasComponent<Temp>(e) || !Matches(e,lateShape??m_Ring)) return false;
            var t = EM.GetComponentData<Temp>(e);
            if (m_ReplacingCover != Entity.Null)
                return t.m_Original == m_ReplacingCover &&
                    (t.m_Flags == TempFlags.Replace || t.m_Flags == (TempFlags.Replace | TempFlags.Essential));
            return IsNewPreview(t);
        }

        internal static bool IsNewPreview(Temp temp) => temp.m_Original == Entity.Null &&
            (temp.m_Flags == TempFlags.Create || temp.m_Flags == (TempFlags.Create | TempFlags.Essential));

        private bool HasOtherSubElements(Entity entity) =>
            (EM.HasBuffer<Game.Areas.SubArea>(entity) && EM.GetBuffer<Game.Areas.SubArea>(entity, true).Length != 0) ||
            (EM.HasBuffer<Game.Net.SubNet>(entity) && EM.GetBuffer<Game.Net.SubNet>(entity, true).Length != 0) ||
            (EM.HasBuffer<Game.Routes.SubRoute>(entity) && EM.GetBuffer<Game.Routes.SubRoute>(entity, true).Length != 0) ||
            (EM.HasBuffer<Game.Vehicles.OwnedVehicle>(entity) && EM.GetBuffer<Game.Vehicles.OwnedVehicle>(entity, true).Length != 0);

        private Entity OwnerOf(Entity entity) => EM.HasComponent<Owner>(entity)
            ? EM.GetComponentData<Owner>(entity).m_Owner : Entity.Null;

        internal string CoverChildProblem(Entity entity, Entity cover)
        {
            if (!Exists(entity)) return "entity-missing";
            if (cover == Entity.Null || OwnerOf(entity) != cover) return "owner-is-not-cover-preview";
            if (!EM.HasComponent<PrefabRef>(entity)) return "prefab-reference-missing";
            if (EM.HasComponent<Building>(entity) || EM.HasComponent<Game.Objects.Moving>(entity) ||
                EM.HasComponent<Game.Vehicles.Vehicle>(entity) || EM.HasComponent<Game.Creatures.Creature>(entity) ||
                EM.HasComponent<Game.Buildings.ServiceUpgrade>(entity) || EM.HasComponent<Game.Areas.Area>(entity) ||
                EM.HasComponent<Storage>(entity) || EM.HasComponent<Game.Net.Edge>(entity) || EM.HasComponent<Game.Net.Node>(entity))
                return "unsupported-active-entity-type";
            if (HasOtherSubElements(entity) ||
                (EM.HasBuffer<Game.Objects.SubObject>(entity) && EM.GetBuffer<Game.Objects.SubObject>(entity, true).Length != 0) ||
                (EM.HasBuffer<Game.Net.SubLane>(entity) && EM.GetBuffer<Game.Net.SubLane>(entity, true).Length != 0))
                return "nested-entities";
            if (EM.HasComponent<Game.Objects.Attached>(entity))
            {
                Entity parent = EM.GetComponentData<Game.Objects.Attached>(entity).m_Parent;
                if (parent != Entity.Null && parent != cover) return "external-attachment";
            }

            Entity prefab = EM.GetComponentData<PrefabRef>(entity).m_Prefab;
            if (!Exists(prefab)) return "prefab-unavailable";
            if (EM.HasComponent<Game.Net.Lane>(entity))
            {
                // AreaConnectionSystem builds secondary lanes whose path nodes all belong
                // to the area itself. An external road or path endpoint is never accepted.
                if (!EM.HasComponent<Game.Net.AreaLane>(entity) || !EM.HasComponent<Game.Net.SecondaryLane>(entity) ||
                    !EM.HasComponent<NetLaneData>(prefab) || EM.HasComponent<Game.Objects.Object>(entity))
                    return "not-a-native-area-lane";
                var lane = EM.GetComponentData<Game.Net.Lane>(entity);
                return lane.m_StartNode.GetOwnerIndex() == cover.Index && lane.m_MiddleNode.GetOwnerIndex() == cover.Index &&
                    lane.m_EndNode.GetOwnerIndex() == cover.Index ? null : "external-lane-endpoint";
            }

            // Static is an instance state. Check the native object archetype and exclude
            // moving and functional entities above, including on previews lacking Static.
            if (!EM.HasComponent<Game.Objects.Object>(entity) || !EM.HasComponent<Game.Objects.Transform>(entity))
                return "not-a-native-cover-object";
            return EM.HasComponent<ObjectData>(prefab) && m_Prefabs.TryGetPrefab<StaticObjectPrefab>(prefab, out _)
                ? null : "not-a-static-object-prefab";
        }

        private bool TryIdentifyPreview(NativeArray<Entity> entities, out Entity cover)
        {
            cover = Entity.Null;
            if (entities.Length == 0 || entities.Length > MaxCoverChildren + 1) return false;

            foreach (Entity entity in entities)
            {
                if (!IsOurTemp(entity)) continue;
                if (cover != Entity.Null) return false;
                cover = entity;
            }
            if (cover == Entity.Null) return false;

            foreach (Entity entity in entities)
            {
                if (entity == cover) continue;
                // This two-stage test replaces a plain cover. Owned children would need
                // their own native identity and cleanup checks across the replacement.
                if (m_ReplacingCover != Entity.Null) return false;
                var temp = EM.GetComponentData<Temp>(entity);
                // Admit only new, passive direct children of the verified cover preview.
                if (CoverChildProblem(entity, cover) != null || !IsNewPreview(temp) || temp.m_Cost != 0) return false;
            }
            return true;
        }

        private void TrackPreview(NativeArray<Entity> entities, Entity cover)
        {
            bool same = m_Candidate == cover && m_CoverChildren.Count == entities.Length - 1;
            if (same)
                foreach (Entity entity in entities)
                    if (entity != cover && !m_CoverChildren.Contains(entity)) { same = false; break; }
            if (same) return;

            m_Candidate = cover;
            m_Stable = 0;
            m_CoverChildren.Clear();
            foreach (Entity entity in entities)
                if (entity != cover) m_CoverChildren.Add(entity);
            if (m_CoverChildren.Count != 0)
                Mod.log.Info($"PREVIEW OWNERSHIP coverPreview={cover} children={string.Join(",", m_CoverChildren)} " +
                    $"ownerLinksMatch={CoverChildLinksMatch(cover)}");
        }

        private bool CoverChildLinksMatch(Entity cover)
        {
            var links = new HashSet<Entity>();
            return TryReadCoverLinks(cover, links) && links.SetEquals(m_CoverChildren);
        }

        internal bool TryReadCoverLinks(Entity cover, HashSet<Entity> links)
        {
            if (EM.HasBuffer<Game.Objects.SubObject>(cover))
            {
                var objects = EM.GetBuffer<Game.Objects.SubObject>(cover, true);
                if (objects.Length > MaxCoverChildren) return false;
                foreach (var reference in objects)
                    if (!links.Add(reference.m_SubObject)) return false;
            }
            if (EM.HasBuffer<Game.Net.SubLane>(cover))
            {
                var lanes = EM.GetBuffer<Game.Net.SubLane>(cover, true);
                if (lanes.Length + links.Count > MaxCoverChildren) return false;
                foreach (var reference in lanes)
                    if (!links.Add(reference.m_SubLane)) return false;
            }
            return true;
        }

        private void LogPreviewConflict(NativeArray<Entity> candidates, Entity cover)
        {
            const int maxSamples = 6;
            int samples = Math.Min(candidates.Length, maxSamples);
            string reason = candidates.Length > 1 ? "extra-temporary-entities" : "candidate-mismatch";
            Mod.log.Warn($"PREVIEW CHECK reason={reason} facility={m_Facility} source={m_Source} " +
                $"definition={m_Def} coverPreview={cover} tempCount={candidates.Length} sampled={samples} " +
                $"expectedPrefab={m_Prefab} expectedLayer=Above expectedNodes={m_Ring.Count}");

            for (int i = 0; i < samples; i++)
            {
                Entity entity = candidates[i];
                var temp = EM.GetComponentData<Temp>(entity);
                Entity prefab = EM.HasComponent<PrefabRef>(entity)
                    ? EM.GetComponentData<PrefabRef>(entity).m_Prefab : Entity.Null;
                string prefabName = prefab != Entity.Null && m_Prefabs.TryGetPrefab<PrefabBase>(prefab, out var prefabAsset)
                    ? prefabAsset.name : "unknown";
                string layer = EM.HasComponent<SurfaceLayerData>(entity)
                    ? EM.GetComponentData<SurfaceLayerData>(entity).m_Layer.ToString() : "missing";
                int rawNodes = EM.HasBuffer<Node>(entity) ? EM.GetBuffer<Node>(entity, true).Length : -1;
                Mod.log.Info($"PREVIEW ENTITY entity={entity} original={temp.m_Original} flags={temp.m_Flags} " +
                    $"isArea={EM.HasComponent<Game.Areas.Area>(entity)} prefab={prefab} prefabName={prefabName} layer={layer} " +
                    $"owner={OwnerOf(entity)} childCheck={CoverChildProblem(entity, cover) ?? "verified"} " +
                    $"isObject={EM.HasComponent<Game.Objects.Object>(entity)} isStatic={EM.HasComponent<Game.Objects.Static>(entity)} " +
                    $"isSecondary={EM.HasComponent<Game.Objects.Secondary>(entity)} isLane={EM.HasComponent<Game.Net.Lane>(entity)} " +
                    $"tempCost={temp.m_Cost} hasStorage={EM.HasComponent<Storage>(entity)} " +
                    $"rawNodes={rawNodes} ringMatches={Matches(entity, m_Ring)} matchesCoverPreview={IsOurTemp(entity)}");
            }
        }

        private string PreviewValidationMessage()
        {
            using var verdicts = m_Verdicts.ToEntityArray(Allocator.Temp);
            var names = new List<string>();
            foreach (Entity entity in verdicts)
            {
                if (!EM.HasComponent<PrefabRef>(entity))
                    continue;
                Entity prefab = EM.GetComponentData<PrefabRef>(entity).m_Prefab;
                if (m_Prefabs.TryGetPrefab<PrefabBase>(prefab, out var verdict) &&
                    !string.IsNullOrWhiteSpace(verdict.name) && !names.Contains(verdict.name))
                    names.Add(verdict.name);
                if (names.Count == 4)
                    break;
            }

            return names.Count == 0
                ? "The game reported a cover-placement warning or error."
                : $"The game refused cover placement ({string.Join(", ", names)}).";
        }

        private bool TryReadPlacementIcon(Entity entity, Entity cover, out ErrorType type, out Entity target)
        {
            type = ErrorType.None;
            target = Entity.Null;
            if (cover == Entity.Null || OwnerOf(entity) != cover ||
                !EM.HasComponent<Game.Notifications.Icon>(entity) ||
                !EM.HasComponent<PrefabRef>(entity) || !EM.HasComponent<Target>(entity))
                return false;
            Entity prefab = EM.GetComponentData<PrefabRef>(entity).m_Prefab;
            if (!EM.HasComponent<ToolErrorData>(prefab)) return false;
            type = EM.GetComponentData<ToolErrorData>(prefab).m_Error;
            target = EM.GetComponentData<Target>(entity).m_Target;
            return true;
        }

        private bool IsAreaType(Entity entity, AreaType type) =>
            Live(entity) && EM.HasComponent<Game.Areas.Area>(entity) &&
            EM.HasComponent<PrefabRef>(entity) &&
            EM.HasComponent<AreaGeometryData>(EM.GetComponentData<PrefabRef>(entity).m_Prefab) &&
            EM.GetComponentData<AreaGeometryData>(EM.GetComponentData<PrefabRef>(entity).m_Prefab).m_Type == type;

        internal string SurfaceRemovalBlock(Entity entity)
        {
            if (!IsAreaType(entity, AreaType.Surface)) return "The target is no longer a live surface.";
            if (entity == m_Source || entity == m_ReplacingCover ||
                EM.HasComponent<LandfillTestCover>(entity) || EM.HasComponent<LandfillExteriorCover>(entity))
                return "This surface belongs to a landfill cover or source.";
            if (OwnerOf(entity) != Entity.Null) return $"This surface is owned by {OwnerOf(entity)}.";
            if (EM.HasComponent<Storage>(entity)) return "This surface has storage.";
            if (EM.HasComponent<Game.Objects.Attached>(entity)) return "This surface is attached to another entity.";
            if (EM.HasComponent<SurfaceLayerData>(entity) &&
                EM.GetComponentData<SurfaceLayerData>(entity).m_Layer == SurfaceLayer.Below)
                return "This Below-layer surface can stay.";
            if (HasOtherSubElements(entity)) return "This surface has attached areas, networks, routes, or vehicles.";
            var links = new HashSet<Entity>();
            return TryReadCoverLinks(entity, links) && links.Count == 0
                ? null : "This surface has linked props or lanes that require manual review.";
        }

        private bool ReadPlacementRules(NativeArray<Entity> all, Entity cover, NativeList<Entity> objects,
            HashSet<Entity> conflicts, out bool hasRecognizedErrors, out string reason)
        {
            hasRecognizedErrors = false;
            var reasons = new HashSet<string>();
            var targets = new HashSet<Entity>();
            foreach (Entity entity in all)
            {
                if (!TryReadPlacementIcon(entity, cover, out var type, out var target))
                {
                    objects.Add(entity);
                    continue;
                }
                hasRecognizedErrors = true;
                targets.Add(target);
                if (type == ErrorType.ExceedsCityLimits && IsAreaType(target, AreaType.MapTile))
                {
                    if (!TileOverrideEnabled(m_Facility))
                        reasons.Add($"Exceeds City Limits at map tile #{target.Index}. Enable Tile limit override for this landfill in Development.");
                    continue;
                }
                if (type != ErrorType.OverlapExisting || !IsAreaType(target, AreaType.Surface))
                {
                    reasons.Add($"The game reported {type} against {target}. This target cannot be handled as a surface conflict.");
                    continue;
                }
                if (m_Facility == m_CappingFacility && EM.HasComponent<LandfillExteriorCover>(target) &&
                    EM.GetComponentData<LandfillExteriorCover>(target).Facility == m_Facility)
                    continue;
                if (!EM.HasComponent<SurfaceLayerData>(target) ||
                    EM.GetComponentData<SurfaceLayerData>(target).m_Layer != SurfaceLayer.Below)
                    conflicts.Add(target);
            }

            using var verdicts = m_Verdicts.ToEntityArray(Allocator.Temp);
            foreach (Entity verdict in verdicts)
            {
                // Native Apply can delete Warning entities or mark Override entities.
                if (!hasRecognizedErrors || (verdict != cover && !targets.Contains(verdict)) ||
                    EM.HasComponent<Warning>(verdict) || EM.HasComponent<Override>(verdict))
                    reasons.Add($"The game reported a separate, unapproved placement verdict on {verdict}.");
            }
            if (reasons.Count != 0)
                foreach (Entity target in conflicts)
                    reasons.Add($"The cover also overlaps surface #{target.Index}.");
            reason = reasons.Count == 0 ? null : string.Join(" ", reasons);
            return reason == null;
        }

        private Entity FindTagged(Entity f)
        {
            Entity found = Entity.Null;
            using var all = m_Covers.ToEntityArray(Allocator.Temp);
            Require(all.Length <= 4096, "Marker scan limit.");
            foreach (Entity e in all)
            {
                var tag = EM.GetComponentData<LandfillTestCover>(e);
                if (tag.Facility != f) continue;
                Require(tag.Version == 1 && found == Entity.Null, "Duplicate or unsupported cover marker.");
                found = e;
            }
            return found;
        }
        private void TryStartStagedCover()
        {
            Entity selected = m_SelectedInfo.selectedEntity;
            if (selected == Entity.Null) selected = m_Tools.selected;
            if ((!StartingCappingCover && selected != m_Request) || !FacilityData(m_Request, out _))
            {
                m_Command = 0;
                if (StartingCappingCover) StopCapping("Capping stopped because the original landfill changed.");
                SetStatus(m_TimedMessage = "Stage 1 cancelled because the selected landfill changed.");
                return;
            }

            double now = UnityEngine.Time.realtimeSinceStartupAsDouble;
            if (StartingCappingCover && m_Simulation.selectedSpeed <= 0)
            {
                m_StageStartDeadline = now + ToolAllowance(m_Request);
                return;
            }
            if (now >= m_StageStartDeadline)
            {
                m_Command = 0;
                HoldFirstCover(PendingToolReason(m_Request), timedOut: true);
                return;
            }
            if (now < m_NextStageStartCheck) return;

            bool firstCheck = m_NextStageStartCheck == 0;
            m_NextStageStartCheck = now + 0.15;
            if (!CoverToolReady(m_Request))
            {
                if (firstCheck)
                {
                    Mod.log.Info($"STAGE START WAIT facility={m_Request} tool={m_Tools.activeTool?.GetType().Name} applyMode={m_Tools.applyMode}");
                    LogPendingEntities(m_Temps, m_Temps.CalculateEntityCountWithoutFiltering(), "Temp");
                    LogPendingEntities(m_Defs, m_Defs.CalculateEntityCountWithoutFiltering(), "CreationDefinition");
                    SetStatus(m_TimedMessage = EngineersFinalizing);
                }
                return;
            }

            m_Command = 0;
            m_TimedMessage = $"{FirstCoverLabel} · checking the placement.";
            bool integrated = StartingCappingCover;
            Begin(timed: !integrated, coverKind: integrated && m_CappingStaged ? m_ResolvedCappingKinds[0] : CoverKind.Grass);
        }

        private void HoldFirstCover(string reason, bool timedOut = false)
        {
            m_StageStartApproval = m_Request;
            string actions = StartingCappingCover ? "Retry the stage, abort, or return to Operating." : "Select Retry staged start to try again.";
            if (timedOut) Mod.log.Info($"first cover retry timed out: {reason}");
            SetStatus(m_TimedMessage = timedOut ? EngineersRetryPrompt(reason) : $"{reason.TrimEnd('.')}. {actions}");
        }

        private bool DeferFirstCoverActivation()
        {
            if (!StartingCappingCover || m_Step != Step.Activate) return false;
            bool ownsTool = m_Tools.activeTool == m_Tool;
            if (ownsTool && NoCompetingDefinitions() && m_Temps.IsEmptyIgnoreFilter && m_Simulation.selectedSpeed > 0)
                return false;

            double now = UnityEngine.Time.realtimeSinceStartupAsDouble;
            if (ownsTool && m_Frames < 12 && now < m_StageStartDeadline) return true;
            Release();
            if (now >= m_StageStartDeadline && m_Simulation.selectedSpeed > 0)
                HoldFirstCover(PendingToolReason(m_Request), timedOut: true);
            else
            {
                m_Command = 4;
                m_NextStageStartCheck = now + 0.15;
                m_TimedMessage = $"Waiting for a clear tool to retry {FirstCoverLabel}.";
                Mod.log.Info($"STAGE START DEFERRED facility={m_Request} reason=tool-activation-conflict");
            }
            return true;
        }

        private void Begin(bool timed, CoverKind coverKind = CoverKind.Grass)
        {
            m_StartTimedStage = timed;
            m_Facility = m_Request;
            RequireQuiet(timed ? "start-staged" : "generate", cappingSite: StartingCappingCover ? m_Facility : Entity.Null);
            Require(TryResolveCover(coverKind, out m_Prefab), "Required cover prefab unavailable or unsupported.");
            if (timed) Require(!HasTimedStage && TryResolveCover(CoverKind.Sand, out _),
                "Sand prefab unavailable or another sequence is already running.");
            m_Source = Source(m_Facility); m_Ring = Ring(m_Source);
            double area = Validate(m_Ring, m_Prefab);
            if (StartingCappingCover) m_CappingMaterialsEstimate = EstimateCappingMaterials(m_Facility, area);
            Require(FindTagged(m_Facility) == Entity.Null, "A marked test cover already exists.");
            var coverPrefabs = KnownCoverPrefabs();
            using (var all = m_Surfaces.ToEntityArray(Allocator.Temp))
            {
                Require(all.Length <= 20000, "Surface census limit; refusing possible duplicate.");
                foreach (Entity e in all)
                    Require(!IsKnownCover(e, coverPrefabs) || !Matches(e,m_Ring),
                        "A matching independent test surface exists; ownership cannot be verified.");
            }
            TryInventory(m_Facility);
            TakeTool();
        }

        private void TakeTool()
        {
            m_Candidate = m_Def = Entity.Null; m_Stable = 0;
            m_Tools.activeTool = m_Tool;
            Move(Step.Activate); SetStatus("Taking native tool control for one surface.");
        }

        public void ToggleSwapPause()
        {
            string refusal = !InGame ? "game unavailable" :
                (m_CappingFacility == Entity.Null && Mod.CurrentSettings?.EnableDevelopmentStateReset != true) ? "test controls disabled" :
                !HasTimedStage ? "no staged cover active" : m_AwaitingRetryApproval ? "waiting for Keep trying" :
                !CanPauseSwap ? "native Apply already requested" : null;
            Mod.log.Info($"STAGE HOLD REQUEST facility={m_TimedFacility} step={m_Step} accepted={refusal == null} " +
                $"reason={refusal ?? "none"}");
            if (refusal != null) return;
            uint frame = m_Simulation.frameIndex;
            if (SwappingCappingCover) ToggleDeliveryPause(frame, m_StageClock);
            m_StageClock.TogglePause(frame);
            if (m_RetryWindowActive) m_RetryClock.TogglePause(frame);
            if (SwappingCappingCover) ToggleCappingAbortPause(frame);
            if (!SwapPaused && m_StageClock.RemainingTicks == 0 &&
                Mod.CurrentSettings?.ReturnToSelectionToolOnOpen == true)
                ReturnToSelectionToolIfIdle();
            Mod.log.Info($"STAGE HOLD facility={m_TimedFacility} paused={SwapPaused} " +
                $"remainingTicks={m_StageClock.RemainingTicks} frame={m_Simulation.frameIndex} speed={m_Simulation.selectedSpeed}");
        }

        public void ContinueSwap()
        {
            if (!InGame || !CanContinueSwap || (!SwappingCappingCover && Mod.CurrentSettings?.EnableDevelopmentStateReset != true)) return;
            m_AwaitingRetryApproval = false;
            m_TimedMessage = EngineersFinalizing;
            Mod.log.Info($"STAGE RETRY APPROVED facility={m_TimedFacility} cover={m_TimedCover}");
        }

        private void AskToContinueSwap(string reason)
        {
            m_RetryWindowActive = m_SwapRetryPending = false;
            m_AwaitingRetryApproval = true;
            m_TimedMessage = SwappingCappingCover
                ? $"The engineers paused work on {NextCoverLabel.ToLowerInvariant()}. {reason.TrimEnd('.')}. {LastPlacedLabel} is still in place. Retry this stage or return to Operating."
                : EngineersRetryPrompt(reason);
            Mod.log.Info($"STAGE RETRY LIMIT facility={m_TimedFacility} cover={m_TimedCover} attempt={m_SwapAttempts}");
        }

        private void CompleteTimedStage(string message)
        {
            StopLateSwap(message);
            m_TimedCover = m_TimedFacility = Entity.Null;
            m_SwapRetryPending = m_RetryWindowActive = m_AwaitingRetryApproval = false;
            m_TimedMessage = message;
        }

        private bool SwapCanRun => m_Simulation.selectedSpeed > 0 && !m_StageClock.Paused &&
            (lateSwapSite!=Entity.Null || SwappingCappingCover || Mod.CurrentSettings?.EnableDevelopmentStateReset == true);

        private void TryStartSwap()
        {
            if (!HasTimedStage || m_AwaitingRetryApproval || m_StageClock.RemainingTicks != 0 || !SwapCanRun) return;
            if (SwappingCappingCover && CurrentCapDeliveryPercent < 100) return;
            uint frame = m_Simulation.frameIndex;
            if (m_RetryWindowActive && m_RetryClock.RemainingTicks == 0)
            {
                if(lateSwapSite!=Entity.Null)CompleteTimedStage(PendingToolReason(m_TimedFacility));
                else if (Live(m_TimedCover)) AskToContinueSwap(PendingToolReason(m_TimedFacility));
                else
                {
                    const string message = "Capping stopped. The last verified cover is no longer present.";
                    if (SwappingCappingCover) StopCapping(message);
                    CompleteTimedStage(message);
                }
                return;
            }
            if (m_SwapRetryPending && unchecked(frame - m_SwapRetryFrame) < SwapRetryTicks) return;
            if (unchecked(frame - m_LastSwapCheck) < 15) return;
            m_LastSwapCheck = frame;

            if (SwappingCappingCover && WaitForTools(m_TimedFacility) && !CoverToolReady(m_TimedFacility))
            {
                double now=UnityEngine.Time.realtimeSinceStartupAsDouble;
                if(m_BackgroundDeadline==0)m_BackgroundDeadline=now+120;
                m_TimedMessage=$"Waiting for open tools. Finish your edit and close the tool to continue ({System.Math.Max(0,System.Math.Ceiling(m_BackgroundDeadline-now))} s).";
                if(now>=m_BackgroundDeadline){
                    m_BackgroundDeadline=0;
                    AskToContinueSwap("Tool queue still busy after two minutes. Finish editing and close the tool");
                }
                return;
            }
            m_BackgroundDeadline=0;
            if(lateSwapSite!=Entity.Null&&UnityEngine.Time.realtimeSinceStartupAsDouble>=lateDeadline){
                CompleteTimedStage("Close other tools before regrading.");return;
            }
            if (!(SwappingCappingCover||lateSwapSite!=Entity.Null ? CoverToolReady(m_TimedFacility) : IsToolQueueClear(m_TimedFacility)))
            {
                m_TimedMessage = $"{EngineersFinalizing} ({PendingToolReason(m_TimedFacility)}).";
                return;
            }
            if (!m_RetryWindowActive)
            {
                m_RetryClock.Start(frame, SwapRetryWindowTicks);
                m_RetryWindowActive = true;
                Mod.log.Info($"STAGE RETRY WINDOW facility={m_TimedFacility} frame={frame} limitTicks={SwapRetryWindowTicks}");
            }

            m_Facility = m_TimedFacility;
            m_ReplacingCover = CreatingExtension ? Entity.Null : m_TimedCover;
            m_Source = Source(m_Facility);
            m_Ring = Ring(m_Source);
            Require(TryResolveCover(NextCoverKind, out m_Prefab), $"The {NextCoverLabel} prefab is unavailable or unsupported");
            double area = Validate(m_Ring, m_Prefab);
            if (SwappingCappingCover) m_CappingMaterialsEstimate = EstimateCappingMaterials(m_Facility, area);
            if(!CreatingExtension)VerifySwapOriginal();
            Require(CreatingExtension||!EM.HasComponent<Hidden>(m_ReplacingCover), "The previous cover is hidden by another operation");
            m_SwapRetryPending = false;
            m_TimedMessage = m_SwapAttempts == 0 ? $"Checking the {NextCoverLabel} replacement."
                : EngineersFinalizing;
            Mod.log.Info($"STAGE SWAP facility={m_Facility} cover={m_ReplacingCover} frame={frame} " +
                $"attempt={++m_SwapAttempts} speed={m_Simulation.selectedSpeed}");
            TakeTool();
        }

        private bool DeferInterruptedSwap()
        {
            if (m_ReplacingCover == Entity.Null || (m_Step != Step.Activate && m_Step != Step.Preview)) return false;
            if (!SwapCanRun)
            {
                if (m_Tools.activeTool == m_Tool && NoCompetingDefinitions())
                {
                    // Keep the verified transaction and its timeout where they were.
                    // Apply has not been requested, so resume can continue this preview.
                    m_Frames--;
                    return true;
                }
                Abort("The editing tool changed while the cover was paused", SwapInterruption.RetryWhenClear);
                return true;
            }
            if (m_RetryWindowActive && m_RetryClock.RemainingTicks == 0)
            {
                if (m_Step == Step.Preview && !m_Verdicts.IsEmptyIgnoreFilter)
                    Abort("Native validation reported a warning or error during the replacement");
                else
                {
                    if (m_Step == Step.Activate && !m_Temps.IsEmptyIgnoreFilter)
                    {
                        using var pending = m_Temps.ToEntityArray(Allocator.Temp);
                        var preview = EM.GetComponentData<Temp>(pending[0]);
                        Mod.log.Info($"COVER_EDIT_WAIT count={pending.Length} first={pending[0]} original={preview.m_Original} flags={preview.m_Flags} tool={m_Tools.activeTool?.GetType().Name}");
                    }
                    Abort(PendingToolReason(), SwapInterruption.AskToContinue);
                }
                return true;
            }

            if (m_Step == Step.Activate && m_Tools.activeTool == m_Tool &&
                (!NoCompetingDefinitions() || !m_Temps.IsEmptyIgnoreFilter))
            {
                m_Frames = 0;
                m_TimedMessage = EngineersFinalizing;
                return true;
            }

            string conflict = m_Tools.activeTool != m_Tool ? "The player changed tools" :
                !NoCompetingDefinitions() ? "Another definition appeared before Apply" : null;
            if (conflict == null) return false;

            // A validation verdict takes priority over a simultaneous tool conflict.
            if (m_Step == Step.Preview && !m_Verdicts.IsEmptyIgnoreFilter)
            {
                using var candidates = m_Temps.ToEntityArray(Allocator.Temp);
                if (candidates.Length > 0) LogPreviewConflict(candidates, m_Candidate);
                Abort("Native validation reported a warning or error during the replacement");
            }
            else Abort(conflict, SwapInterruption.RetryWhenClear);
            return true;
        }

        private void VerifySwapOriginal()
        {
            if(lateSwapSite!=Entity.Null){
                Require(lateToGrass&&PendingDirt(m_Facility)==m_ReplacingCover&&Matches(m_ReplacingCover,lateShape)&&
                    TryResolveGradingDirt(out var soil)&&IsCover(m_ReplacingCover,soil)&&!HasOtherSubElements(m_ReplacingCover)&&
                    TryReadCoverLinks(m_ReplacingCover,new HashSet<Entity>()) ,"The dirt extension changed.");
                return;
            }
            Require(TryResolveCover(m_TimedCoverKind, out Entity originalPrefab) && Live(m_ReplacingCover) &&
                IsCover(m_ReplacingCover, originalPrefab) && FindTagged(m_Facility) == m_ReplacingCover,
                "The previous verified cover is no longer present");
            var tag = EM.GetComponentData<LandfillTestCover>(m_ReplacingCover);
            var links = new HashSet<Entity>();
            Require(tag.Source == m_Source && Matches(m_ReplacingCover, m_Ring) && !HasOtherSubElements(m_ReplacingCover) &&
                TryReadCoverLinks(m_ReplacingCover, links) && links.Count == 0,
                "The previous cover geometry or attached elements changed");
        }

        private static string FormatMaterialEstimate(double area) => string.Format(
            System.Globalization.CultureInfo.InvariantCulture,
            "{{\"area\":{0},\"topsoil\":{1},\"sand\":{2},\"topsoilDepthCm\":{3},\"sandDepthCm\":{4}}}",
            area, area * TopsoilDepthMetres, area * SandDepthMetres, 100 * TopsoilDepthMetres, 100 * SandDepthMetres);

        internal void ReadMaterials(Entity facility)
        {
            if (!InGame || facility == Entity.Null) return;
            string estimate;
            try
            {
                Require(FindSurface(Grass, out Entity grass), "Grass prefab unavailable");
                double area = Validate(Ring(Source(facility)), grass);
                estimate = EstimateCappingMaterials(facility, area);
            }
            catch (Exception ex)
            {
                estimate = "Estimate unavailable. " + ex.Message;
            }
            if (facility == m_CappingFacility) m_CappingMaterialsEstimate = estimate;
            m_MaterialsFacility = facility;
            m_MaterialsEstimate = estimate;
            Mod.log.Info($"MATERIALS facility={facility} {estimate}");
        }
        private void Emit()
        {
            Require(NoCompetingDefinitions() && m_Temps.IsEmptyIgnoreFilter, "Another tool has pending work.");
            Require(Source(m_Facility) == m_Source && Matches(m_Source,m_Ring), "Source boundary changed.");
            bool replacing = m_ReplacingCover != Entity.Null;
            if (replacing)
            {
                VerifySwapOriginal();
                Require(!EM.HasComponent<Hidden>(m_ReplacingCover), "The stage 1 cover became hidden before preview");
            }
            var projected = new List<float3>(m_Ring.Count);
            if (!replacing)
            {
                var heights = m_Terrain.GetHeightData(true);
                foreach (var v in lateShape??m_Ring)
                {
                    var p = new float3(v.x, TerrainUtils.SampleHeight(ref heights,new float3(v.x,0,v.z)),v.z);
                    Require(math.all(math.isfinite(p)), "Terrain height unavailable.");
                    projected.Add(p);
                }
            }
            m_Def = EM.CreateEntity();
            EM.AddComponentData(m_Def,new CreationDefinition {
                m_Prefab = m_Prefab, m_Original = m_ReplacingCover,
                m_Flags = replacing ? CreationFlags.Replace : default
            });
            EM.AddComponentData(m_Def,new SurfaceLayerData(SurfaceLayer.Above));
            var b = EM.AddBuffer<Node>(m_Def);
            if (replacing)
            {
                // Vanilla Replace copies the completed cover's nodes without adding a
                // closing vertex. GenerateAreas only strips that vertex for new areas.
                b.CopyFrom(EM.GetBuffer<Node>(m_ReplacingCover, true).AsNativeArray());
                if (EM.HasBuffer<LocalNodeCache>(m_ReplacingCover))
                    EM.AddBuffer<LocalNodeCache>(m_Def).CopyFrom(EM.GetBuffer<LocalNodeCache>(m_ReplacingCover, true).AsNativeArray());
            }
            else
            {
                foreach (var p in projected) b.Add(new Node(p,float.MinValue));
                b.Add(b[0]);
            }
            EM.AddComponent<Updated>(m_Def);
            m_CanRestoreOriginal = replacing;
            Move(Step.Preview); SetStatus(replacing ? $"Validating {NextCoverLabel} replacement." : $"Validating {FirstCoverLabel} preview.");
        }
        private bool RetireTrackedSwapPreview()
        {
            if (m_Step != Step.Preview || !m_CanRestoreOriginal || !IsOurTemp(m_Candidate)) return false;
            var links = new HashSet<Entity>();
            if (!TryReadCoverLinks(m_Candidate, links) || links.Count != 0) return false;

            // The exact replacement preview was tracked while we controlled the tool. Mark it
            // for native deletion and remove Temp so a later global Apply cannot use it.
            // Never clear or change an unrelated preview to make room for a retry.
            EM.AddComponent<Deleted>(m_Candidate);
            EM.RemoveComponent<Temp>(m_Candidate);
            return true;
        }

        private void Abort(string reason, SwapInterruption interruption = SwapInterruption.Stop)
        {
            Mod.log.Warn($"ABORT step={m_Step} facility={m_Facility} source={m_Source} def={m_Def} candidate={m_Candidate}: {reason}");
            bool replacing = m_ReplacingCover != Entity.Null;
            bool beforeApply = m_Step != Step.Commit;
            bool pendingCandidate = Exists(m_Candidate);
            bool canClear = false;
            bool retiredCandidate = false;
            bool cleaned = true;
            try
            {
                if (m_Tools.activeTool == m_Tool && NoCompetingDefinitions())
                {
                    using var a = m_Temps.ToEntityArray(Allocator.Temp);
                    using var actual = new NativeList<Entity>(a.Length, Allocator.Temp);
                    Entity cover = Entity.Null;
                    foreach (Entity entity in a)
                        if (IsOurTemp(entity)) { cover = entity; break; }
                    foreach (Entity entity in a)
                        if (!TryReadPlacementIcon(entity, cover, out _, out _)) actual.Add(entity);
                    canClear = a.Length == 0 || TryIdentifyPreview(actual.AsArray(), out _);
                }
                DeleteDefinition();
                if (replacing && !canClear) retiredCandidate = RetireTrackedSwapPreview();
                // Native preview hides the original. A refused replacement leaves it
                // alive, so remove the hidden state applied by our verified definition.
                if (m_CanRestoreOriginal && Live(m_ReplacingCover) && EM.HasComponent<Hidden>(m_ReplacingCover))
                {
                    EM.RemoveComponent<Hidden>(m_ReplacingCover);
                    if (!EM.HasComponent<BatchesUpdated>(m_ReplacingCover)) EM.AddComponent<BatchesUpdated>(m_ReplacingCover);
                }
            }
            catch (Exception ex)
            {
                cleaned = false;
                Mod.log.Warn("cleanup uncertainty: " + ex.Message);
            }
            if (replacing)
            {
                bool originalPresent = Live(m_ReplacingCover);
                bool manualRetry = SwappingCappingCover && beforeApply && (canClear || !pendingCandidate || retiredCandidate);
                if (manualRetry && interruption == SwapInterruption.Stop) interruption = SwapInterruption.AskToContinue;
                bool keepPending = lateSwapSite==Entity.Null && originalPresent && cleaned && interruption != SwapInterruption.Stop;
                if (keepPending)
                {
                    m_SwapRetryPending = interruption == SwapInterruption.RetryWhenClear;
                    m_SwapRetryFrame = m_Simulation.frameIndex;
                    m_EndMessage = m_SwapRetryPending ? EngineersFinalizing : reason;
                    m_TimedMessage = m_SwapRetryPending ? m_EndMessage : "Stage 2 ready · waiting to resume.";
                    string disposition = m_SwapRetryPending ? "RETRY" : "DEFERRED";
                    Mod.log.Info($"STAGE {disposition} facility={m_Facility} cover={m_ReplacingCover} " +
                        $"attempt={m_SwapAttempts} originalPresent=True reason={reason}");
                    if (interruption == SwapInterruption.AskToContinue)
                    {
                        AskToContinueSwap(reason);
                        m_EndMessage = m_TimedMessage;
                    }
                }
                else
                {
                    m_EndMessage = $"The engineers stopped work on {NextCoverLabel.ToLowerInvariant()}. {reason.TrimEnd('.')}. " +
                        (originalPresent ? $"{LastPlacedLabel} is still in place. Return to Operating to restart." :
                            "The game may have replaced the previous layer. Inspect the cover before starting another placement.");
                    if (SwappingCappingCover) StopCapping(m_EndMessage);
                    CompleteTimedStage(m_EndMessage);
                    Mod.log.Info($"STAGE STOP facility={m_Facility} cover={m_ReplacingCover} " +
                        $"originalPresent={originalPresent} cleanupConfirmed={cleaned} reason={reason}");
                }
            }
            else
            {
                if (StartingCappingCover && beforeApply && cleaned && (canClear || !pendingCandidate))
                {
                    HoldFirstCover(reason);
                    m_EndMessage = m_TimedMessage;
                }
                else
                {
                    if (StartingCappingCover) StopCapping($"Capping stopped before {FirstCoverLabel} placement was confirmed. {reason.TrimEnd('.')}. Return to Operating to restart.");
                    if (IsCancellingCapping) SetCappingResult(m_Facility, $"{m_CappingCancellation} stopped. {reason.TrimEnd('.')}. Clear active tools and try again.");
                    if (m_StartTimedStage)
                        m_TimedMessage = "Stage 1 stopped. " + reason;
                    m_EndMessage = "Cover action stopped: " + reason;
                }
            }
            if(lateSwapSite!=Entity.Null)CompleteTimedStage(reason);
            if (canClear && m_Tools.activeTool == m_Tool)
            { m_Tool.Next = ApplyMode.Clear; Move(Step.Clear); }
            else { Release(); SetStatus(m_EndMessage); }
        }
        [Preserve]
        protected override void OnUpdate()
        {
            if (!InGame || AdvanceRemoval()) return;
            RefreshLoadedGradedCovers();
            RestoreCappingAfterLoad();
            uint frame = m_Simulation.frameIndex;
            if (m_CappingStep == CappingStep.BeforeCover) SampleCapApplication(frame, m_CappingClock);
            else if (m_CappingStep != CappingStep.None) m_CappingClock.Sample(frame);
            SampleCappingAbortWindow(m_Simulation.frameIndex);
            if (SwappingCappingCover) SampleCapApplication(frame, m_StageClock);
            else if (HasTimedStage) m_StageClock.Sample(frame);
            if (m_RetryWindowActive)
            {
                // An idle retry waits for the player's tool. Once our tool takes control,
                // uncleared previews must time out so the player gets recovery controls.
                bool blockedByEditing = m_Tools.activeTool != m_Tool && !IsToolQueueClear(m_TimedFacility);
                m_RetryClock.Sample(m_Simulation.frameIndex, advance: !blockedByEditing);
            }
            SaveCappingProgress();
            try
            {
                if (m_QueuedCappingReset != Entity.Null)
                {
                    if (m_Step == Step.Idle)
                    {
                        Entity facility = m_QueuedCappingReset;
                        m_QueuedCappingReset = Entity.Null;
                        string result = ResetCapping(facility);
                        if (result.Length != 0) SetCappingResult(facility, result);
                        return;
                    }
                    if (m_Facility == m_QueuedCappingReset && (m_Step == Step.Activate || m_Step == Step.Preview))
                    {
                        Abort("Development reset cancelled the pending cover before Apply");
                        return;
                    }
                }
                if (m_Step == Step.Idle)
                {
                    if (ProcessVisualRepair()) return;
                    if (m_Command == 4) TryStartStagedCover();
                    else if (m_Command == 1)
                    {
                        m_Command = 0;
                        Begin(timed: false);
                    }
                    else if (m_Command == 3) { m_Command = 0; SetStatus(TryInventory(m_Request) ? "Inventory recorded in mod log." : "Inventory unavailable; see mod log."); }
                    else if (m_Command == 0)
                    {
                        AdvanceCapping();
                        if (m_Command == 0) TryStartSwap();
                    }
                    return;
                }
                m_Frames++;
                if (m_Step == Step.Removing)
                {
                    if (!EM.Exists(m_Candidate) && m_CoverChildren.TrueForAll(entity => !EM.Exists(entity)))
                    {
                        Require(Source(m_Facility) == m_Source && Matches(m_Source,m_Ring), "Cover removed but original boundary verification failed");
                        if (HasTimedStage && m_Candidate == m_TimedCover) CompleteTimedStage("Staged cover sequence ended when its current cover was removed.");
                        TryInventory(m_Facility);
                        string removal = IsCancellingCapping ? FinishCappingCancellation(m_Facility)
                            : "Marked test cover removed; source ring still matches.";
                        Release(); SetStatus(removal);
                    }
                    else if (m_Frames > 180)
                    {
                        const string description = "Removal not confirmed. Inspect the test save.";
                        if (IsCancellingCapping) SetCappingResult(m_Facility, description);
                        Release(); SetStatus(description);
                    }
                    return;
                }
                if (m_Step == Step.Clear)
                {
                    if (m_Frames >= 3 || m_Tools.activeTool != m_Tool)
                    {
                        Entity cancel = m_CancelAfterPlacement;
                        m_CancelAfterPlacement = Entity.Null;
                        Release();
                        string result = cancel == Entity.Null ? "" : RecoverCapping(cancel);
                        SetStatus(result.Length == 0 ? m_EndMessage : result);
                    }
                    return;
                }
                if (m_WaitForConflictRemoval)
                {
                    Require(m_Tools.activeTool == m_Tool && NoCompetingDefinitions(),
                        "Another tool interrupted cover placement after the approved surfaces were cleared");
                    Require(m_Frames <= 180, "The removed surface or its preview did not clear");
                    if (!m_Temps.IsEmptyIgnoreFilter || !m_Verdicts.IsEmptyIgnoreFilter || m_Frames < 3) return;
                    m_WaitForConflictRemoval = false;
                    Emit();
                    return;
                }
                if (DeferFirstCoverActivation() || DeferInterruptedSwap()) return;
                bool verifyingCappingApply = m_Step == Step.Commit && (lateSwapSite!=Entity.Null || StartingCappingCover || SwappingCappingCover);
                if (!verifyingCappingApply) Require(m_Tools.activeTool == m_Tool, "Tool changed during transaction");
                if (m_Step == Step.Activate) { if (m_Frames >= 3) Emit(); return; }
                if (m_Step == Step.Preview)
                {
                    if (!NoCompetingDefinitions())
                    {
                        if (m_Frames == 1 || m_Frames == 181)
                            LogPendingEntities(m_Defs, m_Defs.CalculateEntityCountWithoutFiltering(), "CreationDefinition");
                        Require(m_Frames <= 180, "Another tool's active edit definition did not clear. Close the other tool and retry");
                        m_Stable = 0;
                        return;
                    }
                    using var a = m_Temps.ToEntityArray(Allocator.Temp);
                    Entity cover = Entity.Null;
                    foreach (Entity entity in a)
                    {
                        if (!IsOurTemp(entity)) continue;
                        Require(cover == Entity.Null, "More than one matching cover preview");
                        cover = entity;
                    }
                    using var objects = new NativeList<Entity>(a.Length, Allocator.Temp);
                    var conflicts = new HashSet<Entity>();
                    bool placementAllowed = ReadPlacementRules(a, cover, objects, conflicts, out bool recognizedErrors, out string refusal);
                    bool verified = TryIdentifyPreview(objects.AsArray(), out _);
                    if (!placementAllowed)
                    {
                        if (a.Length > 0) LogPreviewConflict(a, cover);
                        Abort(refusal ?? PreviewValidationMessage());
                        return;
                    }
                    if (conflicts.Count != 0 && verified)
                    {
                        if(lateSwapSite!=Entity.Null){Abort("Extension overlaps another surface.");return;}
                        if (!DevelopmentPlacementEnabled)
                        {
                            Abort("The cover overlaps an existing surface. Clear the conflict or use Development controls.");
                            return;
                        }
                        bool sameConflicts = m_PresentedSurfaceConflicts.SetEquals(conflicts);
                        if (!sameConflicts)
                        {
                            ClearPlacementChoice();
                            m_PresentedSurfaceConflicts.UnionWith(conflicts);
                            CanRemovePlacementConflicts = m_ReplacingCover == Entity.Null &&
                                m_VisualRepairSite == Entity.Null;
                            string removalBlock = CanRemovePlacementConflicts ? null :
                                "Automatic removal is available only while placing a new cover.";
                            var labels = new List<string>();
                            foreach (Entity conflict in conflicts)
                            {
                                string blocked = SurfaceRemovalBlock(conflict);
                                CanRemovePlacementConflicts &= blocked == null;
                                Entity prefab = EM.GetComponentData<PrefabRef>(conflict).m_Prefab;
                                string name = m_Prefabs.TryGetPrefab<PrefabBase>(prefab, out var asset)
                                    ? asset.name : "Surface";
                                string layer = EM.HasComponent<SurfaceLayerData>(conflict)
                                    ? EM.GetComponentData<SurfaceLayerData>(conflict).m_Layer.ToString() : "Unknown";
                                if (labels.Count < 4) labels.Add($"{name} [{layer}, #{conflict.Index}]");
                                if (blocked != null && removalBlock == null)
                                    removalBlock = $"{name} #{conflict.Index}: {blocked}";
                            }
                            string more = conflicts.Count > labels.Count ? $" and {conflicts.Count - labels.Count} more" : "";
                            PlacementConflict = $"Cover conflicts with {string.Join(", ", labels)}{more}.";
                            if (removalBlock != null)
                                PlacementConflict += $" Automatic removal unavailable. {removalBlock}";
                            SetStatus(PlacementConflict);
                        }
                        if (m_PlacementChoice == 1 && sameConflicts && CanRemovePlacementConflicts)
                        {
                            foreach (Entity conflict in conflicts)
                                Require(SurfaceRemovalBlock(conflict) == null, "A conflicting surface changed; review it again");
                            foreach (Entity conflict in conflicts)
                            {
                                EM.AddComponent<Deleted>(conflict);
                                Mod.log.Info($"player confirmed removal of conflicting above-layer surface {conflict}");
                            }
                            DeleteDefinition();
                            m_Tool.Next = ApplyMode.Clear;
                            ClearPlacementChoice();
                            m_WaitForConflictRemoval = true;
                            Move(Step.Activate);
                            SetStatus("Waiting for the selected surfaces to clear before retrying.");
                            return;
                        }
                        if (m_PlacementChoice == 2 || m_PlacementChoice == 3)
                        {
                            bool cancel = m_PlacementChoice == 2;
                            Entity facility = m_Facility;
                            ClearPlacementChoice();
                            Abort(cancel ? "Capping cancelled at surface review" : "Remove the conflicting surface manually, then retry the cover");
                            if (cancel && m_Step == Step.Clear) m_CancelAfterPlacement = facility;
                            else if (cancel) RecoverCapping(facility);
                            return;
                        }
                        m_Frames = 0;
                        return;
                    }
                    ClearPlacementChoice();
                    if (m_Frames > 180)
                    {
                        if (a.Length > 0) LogPreviewConflict(a, cover);
                        Abort("The cover preview did not settle. Retry after the pending previews have cleared.");
                        return;
                    }
                    if (!verified)
                    {
                        m_Stable = 0;
                        return;
                    }
                    TrackPreview(objects.AsArray(), cover);
                    if (!CoverChildLinksMatch(cover)) { m_Stable = 0; return; }
                    if (++m_Stable < 5) return;
                    Require(recognizedErrors ? m_Tool.OriginalStillValid : m_Tool.NativeAllowApply,
                        "Vanilla validation refused construction");
                    Require(EM.HasComponent<Game.Areas.Geometry>(m_Candidate) && math.isfinite(EM.GetComponentData<Game.Areas.Geometry>(m_Candidate).m_SurfaceArea) && EM.GetComponentData<Game.Areas.Geometry>(m_Candidate).m_SurfaceArea > 0, "Native geometry not ready");
                    Require(Source(m_Facility) == m_Source && Matches(m_Source,m_Ring), "Landfill boundary changed");
                    if (m_ReplacingCover != Entity.Null) VerifySwapOriginal();
                    Mod.log.Info($"PREVIEW VERIFIED coverPreview={cover} ownedChildren={m_CoverChildren.Count} " +
                        $"children={string.Join(",", m_CoverChildren)}");
                    if(lateSwapSite!=Entity.Null)EM.AddComponentData(m_Candidate,new LateShoulder{Facility=m_Facility});
                    else EM.AddComponentData(m_Candidate,new LandfillTestCover { Version=1, Facility=m_Facility, Source=m_Source });
                    m_Tool.Next = ApplyMode.Apply; Move(Step.Commit);
                    SetStatus("Native Apply requested; verifying the same entity."); return;
                }
                if (m_Step == Step.Commit)
                {
                    if (m_Frames >= 3) DeleteDefinition();
                    Require(m_Frames <= 180, "Commit not confirmed");
                    if (m_Frames < 3 || !Live(m_Candidate)) return;
                    Require(IsCover(m_Candidate, m_Prefab) && !HasOtherSubElements(m_Candidate) && Matches(m_Candidate,lateShape??m_Ring) &&
                        (lateSwapSite!=Entity.Null?EM.HasComponent<LateShoulder>(m_Candidate)&&EM.GetComponentData<LateShoulder>(m_Candidate).Facility==m_Facility:EM.HasComponent<LandfillTestCover>(m_Candidate)), "Committed surface identity changed");
                    if(lateSwapSite==Entity.Null){
                        var tag = EM.GetComponentData<LandfillTestCover>(m_Candidate);
                        Require(tag.Version == 1 && tag.Facility == m_Facility && tag.Source == m_Source, "Committed marker mismatch");
                    }
                    if (verifyingCappingApply)
                    {
                        // Apply has already been requested. Reconcile its exact cover and children before
                        // examining the tool queue for the next layer. Another tool may have opened meanwhile.
                        if (Exists(m_ReplacingCover) || m_CoverChildren.Exists(entity =>
                            Exists(entity) && EM.HasComponent<Temp>(entity))) return;
                    }
                    else
                    {
                        if (!m_Temps.IsEmptyIgnoreFilter) return;
                        Require(NoCompetingDefinitions(), "Unexpected pending definitions after Apply");
                    }
                    Require(CoverChildLinksMatch(m_Candidate) &&
                        m_CoverChildren.TrueForAll(entity => Live(entity) && CoverChildProblem(entity, m_Candidate) == null),
                        "Native Apply changed the verified cover objects; inspect the test save");
                    Require(Source(m_Facility) == m_Source && Matches(m_Source,m_Ring), "Original source changed during Apply; inspect before continuing");
                    if (m_VisualRepairSite != Entity.Null)
                    {
                        EM.SetComponentData(m_VisualRepairSite, new LandfillCappingPlan { Cover = m_Candidate });
                        FinishVisualRepair();
                        Release();
                        SetStatus("Verified landfill cover restored.");
                        return;
                    }
                    bool replacing = m_ReplacingCover != Entity.Null;
                    string label = replacing ? NextCoverLabel : FirstCoverLabel;
                    string committed = $"{label} committed.";
                    if (replacing)
                    {
                        Require(!Exists(m_ReplacingCover), "Native replacement left the previous cover active");
                        Mod.log.Info($"STAGE COMPLETE facility={m_Facility} cover={label} old={m_ReplacingCover} " +
                            $"new={m_Candidate} frame={m_Simulation.frameIndex}");
                    }
                    if(lateSwapSite!=Entity.Null){
                        FinishLateSwap();
                        CompleteTimedStage(committed);
                        if(lateToGrass&&EM.HasComponent<LateParkPending>(m_Facility))
                            World.GetExistingSystemManaged<LandfillPreparationSystem>().PublishLatePark(m_Facility);
                    }
                    else if (StartingCappingCover || SwappingCappingCover)
                        TrackCommittedCappingCover(replacing);
                    else if (replacing)
                        CompleteTimedStage(committed);
                    else if (m_StartTimedStage)
                        StartNextCover(m_Facility, m_Candidate, CoverKind.Grass, CoverStageClock.DurationTicks);
                    Mod.log.Info($"COMMITTED cover={m_Candidate} facility={m_Facility} storage={m_Source}");
                    TryInventory(m_Facility); Release(); SetStatus(committed);
                }
            }
            catch (InvalidOperationException ex) { Abort(ex.Message); }
            catch (Exception ex)
            {
                Mod.log.Warn($"native cover transaction exception: {ex}");
                Abort("The game could not verify the current cover operation");
            }
        }
        // Called only in PreTool, so normal game deletion systems see the mark in order.
        internal void RemovePending()
        {
            if (!InGame || m_Command != 2 || m_Step != Step.Idle) return;
            try
            {
                if (IsCancellingCapping && !IsToolQueueClear())
                {
                    Require(UnityEngine.Time.realtimeSinceStartupAsDouble < m_AbortRemovalDeadline,
                        $"Editing tools stayed busy ({PendingToolReason()}). Close the editing tool, or enable Return to selection tool when Management opens for an idle tool, then retry");
                    return;
                }
                if (m_RemovalWaitFrames != 0)
                {
                    Entity selected = m_SelectedInfo.selectedEntity;
                    if (selected == Entity.Null) selected = m_Tools.selected;
                    Require(selected == m_Request, "Selection changed while waiting for removal");
                }
                if (!RequireQuiet("remove", waitForAreaCreation: true)) return;
                m_Command = 0;
                m_Facility = m_Request;
                Require(FacilityData(m_Facility,out _), "Select the original landfill.");
                Entity e = FindTagged(m_Facility);
                if (IsCancellingCapping)
                    Require(HasCappingPlan(m_Facility) &&
                        EM.GetComponentData<LandfillCappingPlan>(m_Facility).Cover == e,
                        "The cover no longer matches the capping plan");
                if (m_CappingCancellation == CappingCancellation.Abort)
                    Require(m_Closure.GetPhase(m_Facility) == LandfillLifecyclePhase.Capping,
                        "The landfill is no longer in Capping");
                Require(Live(e) && IsKnownCover(e, KnownCoverPrefabs()), "No uniquely marked independent test cover. Never remove by location alone.");
                Require(!HasOtherSubElements(e), "Cover has unexpected attached elements; manual inspection required");
                var tag = EM.GetComponentData<LandfillTestCover>(e);
                m_Source = Source(m_Facility); m_Ring = Ring(m_Source);
                Require(tag.Source == m_Source && Matches(e,m_Ring), "Source or cover geometry changed; manual inspection required.");
                m_CoverChildren.Clear();
                var links = new HashSet<Entity>();
                Require(TryReadCoverLinks(e, links), "Cover links are duplicated or exceed the limit");
                foreach (Entity child in links)
                {
                    string problem = CoverChildProblem(child, e);
                    Require(Live(child) && problem == null,
                        $"Unexpected cover link ({child}, {problem ?? "temporary"}); manual inspection required");
                    m_CoverChildren.Add(child);
                }
                TryInventory(m_Facility);
                Mod.log.Info($"REMOVE VERIFIED facility={m_Facility} cover={e} ownedChildren={m_CoverChildren.Count}");
                EM.AddComponent<Deleted>(e);
                m_Candidate = e; Move(Step.Removing); SetStatus("Marked only the test cover for native deletion.");
            }
            catch (Exception ex)
            {
                if (IsCancellingCapping) SetCappingResult(m_Request, $"{m_CappingCancellation} refused. {ex.Message}.");
                Release(); SetStatus("Removal refused: " + ex.Message);
            }
        }
    }

    public partial class LandfillSurfaceRemoval : GameSystemBase
    {
        private LandfillSurfacePrototype m_Surface;
        [Preserve]
        protected override void OnCreate() { base.OnCreate(); m_Surface = World.GetOrCreateSystemManaged<LandfillSurfacePrototype>(); }
        [Preserve]
        protected override void OnUpdate()
        {
            m_Surface.ProcessMaintenanceRequest();
            if (!m_Surface.MaintenanceLocksWork) m_Surface.RemovePending();
        }
    }

    public partial class LandfillSurfaceUI : UISystemBase
    {
        private LandfillSurfacePrototype m_Surface;
        private SelectedInfoUISystem m_Selected;
        private ToolSystem m_Tools;
        private ValueBinding<string> m_Status;
        private ValueBinding<bool> m_Busy;
        private ValueBinding<string> m_StageStatus, m_Materials;
        private ValueBinding<bool> m_StageActive, m_StagePaused, m_CanPauseSwap, m_CanContinueSwap;
        private ValueBinding<bool> m_SelectedStageActive;
        private ValueBinding<bool> m_CanContinueStageStart;
        private ValueBinding<bool> m_CanUseStandaloneCover;
        private ValueBinding<bool> m_TileOverride, m_SelectionOverride, m_CanRemoveConflicts, m_AreaPlacementOverride;
        private ValueBinding<string> m_PlacementConflict;
        [Preserve]
        protected override void OnCreate()
        {
            base.OnCreate();
            m_Surface = World.GetOrCreateSystemManaged<LandfillSurfacePrototype>();
            m_Selected = World.GetOrCreateSystemManaged<SelectedInfoUISystem>();
            m_Tools = World.GetOrCreateSystemManaged<ToolSystem>();
            AddBinding(m_Status = new ValueBinding<string>("landfillSurfaceTest","status","Surface test not ready"));
            AddBinding(m_Busy = new ValueBinding<bool>("landfillSurfaceTest","busy",true));
            AddBinding(m_StageStatus = new ValueBinding<string>("landfillSurfaceTest", "stageStatus", "No staged cover running."));
            AddBinding(m_Materials = new ValueBinding<string>("landfillSurfaceTest", "materials", ""));
            AddBinding(m_StageActive = new ValueBinding<bool>("landfillSurfaceTest", "stageActive", false));
            AddBinding(m_SelectedStageActive = new ValueBinding<bool>("landfillSurfaceTest", "selectedStageActive", false));
            AddBinding(m_StagePaused = new ValueBinding<bool>("landfillSurfaceTest", "stagePaused", false));
            AddBinding(m_CanPauseSwap = new ValueBinding<bool>("landfillSurfaceTest", "canPauseSwap", false));
            AddBinding(m_CanContinueSwap = new ValueBinding<bool>("landfillSurfaceTest", "canContinueSwap", false));
            AddBinding(m_CanContinueStageStart = new ValueBinding<bool>("landfillSurfaceTest", "canContinueStageStart", false));
            AddBinding(m_CanUseStandaloneCover = new ValueBinding<bool>("landfillSurfaceTest", "canUseStandaloneCover", true));
            AddBinding(m_TileOverride = new ValueBinding<bool>("landfillSurfaceTest", "tileOverride", false));
            AddBinding(m_SelectionOverride = new ValueBinding<bool>("landfillSurfaceTest", "selectionOverride", false));
            AddBinding(m_AreaPlacementOverride = new ValueBinding<bool>("landfillSurfaceTest", "areaPlacementOverride", false));
            AddBinding(m_CanRemoveConflicts = new ValueBinding<bool>("landfillSurfaceTest", "canRemoveConflicts", false));
            AddBinding(m_PlacementConflict = new ValueBinding<string>("landfillSurfaceTest", "placementConflict", ""));
            AddBinding(new TriggerBinding("landfillSurfaceTest", "toggleTileOverride", () =>
                m_Surface.ToggleTileOverride(SelectedFacility())));
            AddBinding(new TriggerBinding("landfillSurfaceTest", "toggleSelectionOverride", () =>
                m_Surface.ToggleSelectionOverride(SelectedFacility())));
            AddBinding(new TriggerBinding("landfillSurfaceTest", "toggleAreaPlacementOverride", () =>
                World.GetExistingSystemManaged<LandfillAreaPlacementOverride>()?.Toggle(SelectedFacility())));
            AddBinding(new TriggerBinding<int>("landfillSurfaceTest", "choosePlacementConflict", choice =>
                m_Surface.ChoosePlacementConflict(SelectedFacility(), choice)));
            AddBinding(new TriggerBinding("landfillSurfaceTest","generate",() => Request(1)));
            AddBinding(new TriggerBinding("landfillSurfaceTest","remove",() => Request(2)));
            AddBinding(new TriggerBinding("landfillSurfaceTest","inventory",() => Request(3)));
            AddBinding(new TriggerBinding("landfillSurfaceTest", "startStaged", () => Request(4)));
            AddBinding(new TriggerBinding("landfillSurfaceTest", "estimateMaterials", () =>
                m_Surface.ReadMaterials(SelectedFacility())));
            AddBinding(new TriggerBinding("landfillSurfaceTest", "toggleSwapPause", () =>
            {
                if (m_Surface.HasStagedCoverFor(SelectedFacility())) m_Surface.ToggleSwapPause();
            }));
            AddBinding(new TriggerBinding("landfillSurfaceTest", "continueSwap", () =>
            {
                if (m_Surface.HasStagedCoverFor(SelectedFacility())) m_Surface.ContinueSwap();
            }));
            AddBinding(new TriggerBinding("landfillSurfaceTest", "continueStageStart", () =>
                m_Surface.ContinueStageStart(SelectedFacility())));
        }

        private Entity SelectedFacility()
        {
            var management = World.GetExistingSystemManaged<LandfillLifecycleUISystem>();
            if (management != null) return management.GetSelected();
            Entity selected = m_Selected.selectedEntity;
            return selected == Entity.Null ? m_Tools.selected : selected;
        }

        private void Request(int command)
        {
            if (Mod.CurrentSettings == null || !Mod.CurrentSettings.EnableDevelopmentStateReset) return;
            m_Surface.Queue(SelectedFacility(),command);
        }
        [Preserve]
        protected override void OnUpdate()
        {
            Entity selected = SelectedFacility();
            bool selectedStage = m_Surface.HasStagedCoverFor(selected);
            m_Status.Update(m_Surface.Status);
            m_Busy.Update(m_Surface.Busy);
            m_StageStatus.Update(m_Surface.TimedStatus);
            m_Materials.Update(m_Surface.MaterialsEstimate(selected));
            m_StageActive.Update(m_Surface.HasTimedStage);
            m_SelectedStageActive.Update(selectedStage);
            m_StagePaused.Update(selectedStage && m_Surface.SwapPaused);
            m_CanPauseSwap.Update(selectedStage && m_Surface.CanPauseSwap);
            m_CanContinueSwap.Update(selectedStage && m_Surface.CanContinueSwap);
            m_CanContinueStageStart.Update(m_Surface.CanContinueStageStart(selected));
            m_CanUseStandaloneCover.Update(m_Surface.CanUseStandaloneCoverControls(selected));
            m_TileOverride.Update(m_Surface.TileOverrideEnabled(selected));
            m_SelectionOverride.Update(m_Surface.SelectionOverrideEnabled(selected));
            m_AreaPlacementOverride.Update(World.GetExistingSystemManaged<LandfillAreaPlacementOverride>()?.EnabledFor(selected) == true);
            m_CanRemoveConflicts.Update(m_Surface.CanRemovePlacementConflicts);
            m_PlacementConflict.Update(m_Surface.PlacementConflict);
        }
    }
}

