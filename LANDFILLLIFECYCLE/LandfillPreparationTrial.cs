#if LANDFILL_PREPARATION_TRIAL
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Colossal.IO.AssetDatabase;
using Colossal.Serialization.Entities;
using Game;
using Game.Areas;
using Game.Assets;
using Game.Common;
using Game.Economy;
using Game.Prefabs;
using Game.SceneFlow;
using Game.Serialization;
using Game.Simulation;
using Game.Tools;
using Game.UI.InGame;
using Game.UI.Menu;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UTime = UnityEngine.Time;

namespace LANDFILLLIFECYCLE
{
    public sealed partial class LandfillPreparationTrial : GameSystemBase
    {
        private const string SourceId = "7e417b9614014ae19284ce705d62f0b3";
        private const string SaveName = "South MountainT - V511 Preparation Revision";
        private const string HandoffSourceId = "96cdd16a59dfd06834fd632dd6993820";
        private const string HandoffSaveName = "South MountainT - V511 Inner Rim Ready";
        private static string ConfigPath => Path.Combine(Application.persistentDataPath, "Mods",
            "LANDFILLLIFECYCLE", "Edge9TerrainTrial.txt");
        internal static bool Configured => File.Exists(ConfigPath);

        private enum Step
        {
            Off, Setup, Progress, Review, ReloadReview, Saving, HandoffProgress, HandoffCapping, HandoffReview,
            WasteReview, ResizeWaiting, ResizeWork, PhysicalSurvey, PhysicalFence, PhysicalVerify, PhysicalReload,
            FenceReplacement, FenceVerification, ShoulderEmit, ShoulderPreview, ShoulderCommit, ShoulderReview,
            ShoulderCompareSave, TimedButtonWaiting, TimedSurvey, TimedWork, TimedRatioCover, RatioTerrainTrace,
            TimedTerrainRefresh, AwaitSecondSite, RatioCancellationReview, RatioCoverRetryWaiting, BuildingBlendReview,
            LargerLotEmit, LargerLotPreview, LargerLotCommit, CornerPreviewClearing, CornerPlacementVerification, PreGradeReview,
            PreGradeWaitingForLandfill,
            CornerPlacementSaveReady, CornerCapping, CornerSeamSurvey, CornerSeamVerify, PlayerOutwardReload
        }
        private Step m_Step;
        private bool m_Loaded, m_Reload, m_Handoff, m_HandoffReload;
        private bool m_PlayerOutwardSmoke;
        private int m_CheckFrame;
        private string m_Directory;
        private DateTime m_Deadline;
        private SimulationSystem m_Simulation;
        private LandfillPreparationSystem m_Preparation;
        private Entity m_Facility;
        private byte[] m_Before;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            m_Preparation = World.GetOrCreateSystemManaged<LandfillPreparationSystem>();
        }

        protected override void OnGameLoaded(Context context)
        {
            ClearWasteSurface();
            m_Loaded = false;
            m_PlayerOutwardSmoke = false;
            m_Facility = Entity.Null;
            m_OriginalTrialSites = null;
            m_LivePlateauTestCells = null;
            m_Step = Step.Off;
            if (context.purpose != Purpose.LoadGame || !Configured) return;
            string[] setup = File.ReadAllLines(ConfigPath);
            if (setup.Length != 3 ||
                (setup[0] != "preparation" && setup[0] != "preparation-reload" &&
                 setup[0] != "preparation-handoff" && setup[0] != "preparation-handoff-reload" &&
                 setup[0] != "waste-surface" && setup[0] != "resize-resurvey" && setup[0] != "resize-reload" &&
                 setup[0] != "physical-edge" && setup[0] != "physical-edge-reload" &&
                 setup[0] != "fence-replacement" && setup[0] != "fence-replacement-reload" &&
                 setup[0] != "shoulder-surface" && setup[0] != "shoulder-surface-reload" &&
                 setup[0] != "shoulder-compare" && setup[0] != "shoulder-above-reload" && setup[0] != "shoulder-below-reload" &&
                 setup[0] != "shoulder-below-fence-guard" && setup[0] != "timed-precap" && setup[0] != "timed-precap-reload" &&
                 setup[0] != "timed-precap-button" && setup[0] != "timed-ratio-precap-button" &&
                 setup[0] != "timed-ratio-precap-retry" && setup[0] != "ratio-site-inventory" &&
                 setup[0] != "ratio-second-site" && setup[0] != "ratio-second-site-reload" && setup[0] != "ratio-site-create" &&
                 setup[0] != "ratio-single-mound" && setup[0] != "ratio-single-mound-reload" &&
                 setup[0] != "ratio-corner-first" && setup[0] != "ratio-corner-first-reload" &&
                 setup[0] != "ratio-corner-site-create" && setup[0] != "ratio-corner-site" && setup[0] != "ratio-corner-site-reload" &&
                 setup[0] != "ratio-corner-enlarge" && setup[0] != "ratio-corner-site-enlarge" &&
                 setup[0] != "timed-ratio-quote" && setup[0] != "timed-ratio-cap-reload" &&
                 setup[0] != "timed-ratio-terrain-trace" && setup[0] != "timed-ratio-terrain-calibration" && setup[0] != "pre-grade-smoke") ||
                !Guid.TryParseExact(setup[1], "N", out _) || !Directory.Exists(setup[2]) ||
                !string.Equals(context.instigatorGuid.ToString(), setup[1], StringComparison.OrdinalIgnoreCase)) return;
            m_RatioSiteInventory = setup[0] == "ratio-site-inventory";
            m_PreGradeSmoke = setup[0] == "pre-grade-smoke";
            m_RatioSiteCreate = setup[0] == "ratio-site-create" || setup[0] == "ratio-corner-site-create";
            m_RatioSecondSite = setup[0] == "ratio-second-site" || setup[0] == "ratio-second-site-reload" ||
                setup[0] == "ratio-corner-site" || setup[0] == "ratio-corner-site-reload" ||
                setup[0] == "ratio-corner-site-enlarge" || m_RatioSiteCreate;
            m_CornerEnlarge = setup[0] == "ratio-corner-enlarge" || setup[0] == "ratio-corner-site-enlarge";
            m_CornerTrial = setup[0] == "ratio-corner-first" || setup[0] == "ratio-corner-first-reload" ||
                setup[0] == "ratio-corner-site-create" || setup[0] == "ratio-corner-site" ||
                setup[0] == "ratio-corner-site-reload" || m_CornerEnlarge;
            m_AdjacentCornerTrial = m_CornerTrial && File.Exists(Path.Combine(setup[2], "adjacent-corner-trial.txt"));
            m_PerimeterCornerTrial = m_CornerTrial && File.Exists(Path.Combine(setup[2], "perimeter-corner-trial.txt"));
            m_PerimeterPadTrial = m_PerimeterCornerTrial && File.Exists(Path.Combine(setup[2], "perimeter-pad-trial.txt"));
            m_SingleMoundTrial = setup[0] == "ratio-single-mound" || setup[0] == "ratio-single-mound-reload" || m_CornerTrial;
            m_WastePreview = setup[0] == "waste-surface";
            m_ResizePreview = setup[0] == "resize-resurvey";
            m_ResizeReload = setup[0] == "resize-reload";
            m_HandoffReload = setup[0] == "preparation-handoff-reload";
            m_ShoulderEarlyFenceGuard = setup[0] == "shoulder-below-fence-guard";
            m_ShoulderCompare = m_ShoulderEarlyFenceGuard || setup[0] == "shoulder-compare" ||
                setup[0] == "shoulder-above-reload" || setup[0] == "shoulder-below-reload";
            m_ShoulderLayer = m_ShoulderEarlyFenceGuard || setup[0] == "shoulder-below-reload" ? SurfaceLayer.Below : SurfaceLayer.Above;
            m_ShoulderReload = m_ShoulderEarlyFenceGuard || setup[0] == "shoulder-surface-reload" ||
                setup[0] == "shoulder-above-reload" || setup[0] == "shoulder-below-reload";
            m_ShoulderTrial = m_ShoulderReload || setup[0] == "shoulder-surface" || m_ShoulderCompare;
            m_FenceReplacement = m_ShoulderTrial || setup[0] == "fence-replacement" || setup[0] == "fence-replacement-reload";
            m_FenceReload = setup[0] == "fence-replacement-reload";
            m_PhysicalReload = setup[0] == "physical-edge-reload" || m_FenceReplacement;
            m_Physical = m_PhysicalReload || setup[0] == "physical-edge";
            m_TimedReload = setup[0] == "timed-precap-reload";
            m_TimedRatioQuote = setup[0] == "timed-ratio-quote";
            m_RatioTerrainCalibration = setup[0] == "timed-ratio-terrain-calibration";
            m_RatioTerrainTrace = setup[0] == "timed-ratio-terrain-trace" || m_RatioTerrainCalibration;
            m_TimedRatioReload = setup[0] == "timed-ratio-cap-reload" || m_RatioTerrainTrace ||
                setup[0] == "ratio-second-site-reload" || setup[0] == "ratio-single-mound-reload" ||
                setup[0] == "ratio-corner-first-reload" || setup[0] == "ratio-corner-site-reload";
            m_TimedRatioReplay = setup[0] == "timed-ratio-precap-retry" || setup[0] == "ratio-second-site" ||
                setup[0] == "ratio-single-mound" || setup[0] == "ratio-corner-first" || setup[0] == "ratio-corner-site" ||
                m_CornerEnlarge || m_RatioSiteCreate;
            m_TimedRatioFixture = setup[0] == "timed-ratio-precap-button" || m_TimedRatioReplay;
            m_TimedButton = m_TimedRatioQuote || m_TimedRatioFixture || setup[0] == "timed-precap-button";
            m_TimedTrial = m_TimedRatioReload || m_TimedReload || m_TimedButton || setup[0] == "timed-precap";
            m_Reload = m_TimedRatioReload || m_TimedReload || m_ResizeReload || m_HandoffReload || m_PhysicalReload || setup[0] == "preparation-reload";
            m_Handoff = setup[0] == "preparation-handoff";
            if ((m_Handoff && setup[1] != HandoffSourceId) ||
                (!m_Handoff && !m_Reload && !m_RatioSiteInventory && !m_RatioSecondSite && !m_PreGradeSmoke && setup[1] != SourceId) || (m_Reload && (setup[1] == SourceId ||
                !File.Exists(Path.Combine(setup[2], "saved-id.txt")) ||
                File.ReadAllText(Path.Combine(setup[2], "saved-id.txt")).Trim() != setup[1]))) return;
            m_Directory = setup[2];
            m_Loaded = true;
            World.GetOrCreateSystemManaged<AutoSaveSystem>().Enabled = false;
            Log($"LOAD phase={setup[0]} id={setup[1]}");
        }

        protected override void OnGameLoadingComplete(Purpose purpose, GameMode mode)
        {
            if (!m_Loaded || purpose != Purpose.LoadGame || mode != GameMode.Game) return;
            m_Simulation.selectedSpeed = 0f;
            m_CheckFrame = UTime.frameCount + 120;
            m_Step = Step.Setup;
        }

        protected override void OnUpdate()
        {
            if (m_Step == Step.Off || m_Step == Step.Saving || m_Step == Step.RatioCoverRetryWaiting ||
                UTime.frameCount < m_CheckFrame) return;
            try
            {
                if (m_Step == Step.Setup) Setup();
                else if (m_Step == Step.PlayerOutwardReload)
                {
                    VerifyPlayerOutwardReadback(finished: true);
                    Finish("PLAYER_OUTWARD_RELOAD_VERIFIED");
                }
                else if (m_Step == Step.PreGradeWaitingForLandfill)
                {
                    Require(DateTime.UtcNow < m_Deadline, "No landfill was placed in the disposable city.");
                    m_CheckFrame = UTime.frameCount + 45;
                    Setup();
                }
                else if (m_Step == Step.PreGradeReview) VerifyPreGradeSmoke();
                else if (m_PreGradeSmoke && m_Step == Step.Review)
                {
                    if (DateTime.UtcNow >= m_Deadline) Finish("PRE_GRADE_SMOKE_COMPLETE");
                }
                else if (m_Step == Step.AwaitSecondSite) FindNewRatioSite();
                else if (m_Step == Step.HandoffProgress) FinishRecordedMove();
                else if (m_Step == Step.HandoffCapping) VerifyCappingHandoff();
                else if (m_Step == Step.HandoffReview)
                {
                    if (DateTime.UtcNow >= m_Deadline) Finish("HANDOFF_COMPLETE");
                }
                else if (m_Step == Step.ReloadReview)
                {
                    if (DateTime.UtcNow >= m_Deadline)
                    {
                        if (m_RatioTerrainTrace) Finish("RATIO_TERRAIN_TRACE_COMPLETE");
                        else if (m_TimedRatioReload)
                            Finish(m_RatioComposedDifference ? "RATIO_CAP_RELOAD_COMPOSED_DIFFERENCE" : "RATIO_CAP_RELOAD_COMPLETE");
                        else Finish(m_TimedRatioQuote ? "RATIO_QUOTE_COMPLETE" : "RELOAD_COMPLETE");
                    }
                }
                else if (m_Step == Step.WasteReview) VerifyWasteSurface();
                else if (m_Step == Step.ResizeWaiting) ReadResizeTrial();
                else if (m_Step == Step.ResizeWork) VerifyResizeGrade();
                else if (m_Step == Step.PhysicalSurvey) PlanPhysicalEdge();
                else if (m_Step == Step.PhysicalFence) ApplyPhysicalTerrain();
                else if (m_Step == Step.PhysicalVerify) VerifyPhysicalApply();
                else if (m_Step == Step.PhysicalReload) VerifyPhysicalReload();
                else if (m_Step == Step.FenceReplacement) PlaceFenceReplacement();
                else if (m_Step == Step.FenceVerification) VerifyFenceReplacement();
                else if (m_Step == Step.ShoulderEmit) EmitShoulderSurface();
                else if (m_Step == Step.ShoulderPreview) VerifyShoulderPreview();
                else if (m_Step == Step.ShoulderCommit) VerifyShoulderCommit();
                else if (m_Step == Step.CornerPreviewClearing) VerifyCornerPreviewCleared();
                else if (m_Step == Step.CornerPlacementVerification) VerifyCornerPlacement();
                else if (m_Step == Step.CornerPlacementSaveReady) SaveCornerPlacementWhenReady();
                else if (m_Step == Step.CornerCapping) WatchCornerCapping();
                else if (m_Step == Step.CornerSeamSurvey) PlanCornerSeam();
                else if (m_Step == Step.CornerSeamVerify) VerifyCornerSeam();
                else if (m_Step == Step.ShoulderReview) ReviewShoulderSurface();
                else if (m_Step == Step.ShoulderCompareSave) BeginShoulderReview();
                else if (m_Step == Step.TimedSurvey) ReadTimedSurvey();
                else if (m_Step == Step.TimedWork) AdvanceTimedPreparation();
                else if (m_Step == Step.TimedRatioCover) VerifyTimedRatioCover();
                else if (m_Step == Step.RatioCancellationReview) VerifyRatioCancellation();
                else if (m_Step == Step.RatioTerrainTrace) AdvanceRatioTerrainTrace();
                else if (m_Step == Step.BuildingBlendReview) AdvanceBuildingBlendTrial();
                else if (m_Step == Step.LargerLotEmit) EmitLargerCornerLot();
                else if (m_Step == Step.LargerLotPreview) VerifyLargerCornerPreview();
                else if (m_Step == Step.LargerLotCommit) VerifyLargerCornerCommit();
                else if (m_Step == Step.TimedTerrainRefresh) FinishTimedTerrainRefresh();
                else if (m_Step == Step.TimedButtonWaiting)
                {
                    if (m_RatioSecondSite || m_SingleMoundTrial) ExportSecondSiteSurvey();
                }
                else UpdateWork();
            }
            catch (Exception error)
            {
                Log($"ERROR {error}");
                if (m_CornerFinishPreview) ClearCornerFinishPreview();
                RestoreOpenedCornerFence();
                if (TryPauseTimedPreflight(error)) return;
                if (m_RatioTerrainTrace && m_RatioTerrainMutation) RestoreRatioTerrainTrace();
                if (m_BlendHarmony != null) RestoreBuildingBlendTrial();
                if (m_Physical && !m_PhysicalReload) RollbackPhysical();
                if (m_CornerSeamWritten) WriteRatioPatches(graded: false);
                Finish("NO_VERIFIED_SAVE");
            }
        }

        private void Setup()
        {
            using var sites = GetEntityQuery(ComponentType.ReadOnly<Storage>(), ComponentType.ReadOnly<Owner>(),
                ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>()).ToEntityArray(Allocator.Temp);
            var prefabs = World.GetExistingSystemManaged<PrefabSystem>();
            if (m_PreGradeSmoke)
            {
                BeginPreGradeSmoke(sites);
                return;
            }
            if (m_RatioSiteInventory)
            {
                ExportRatioSiteInventory(sites, prefabs);
                Finish("RATIO_SITE_INVENTORY_COMPLETE");
                return;
            }
            if (m_RatioSiteCreate && m_OriginalTrialSites == null)
            {
                m_OriginalTrialSites = sites.ToArray().ToHashSet();
                ExportRatioSiteInventory(sites, prefabs);
                FocusSecondSitePlacement();
                m_Step = Step.AwaitSecondSite;
                Log($"SECOND_SITE_AWAITING_NATIVE_PLACEMENT existingStorageAreas={sites.Length}");
                return;
            }
            float2 sitePosition = m_RatioSecondSite ? ReadSecondSitePosition() : new float2(-133.657f, -1923.873f);
            foreach (Entity area in sites)
            {
                Entity owner = EntityManager.GetComponentData<Owner>(area).m_Owner;
                if (!EntityManager.HasComponent<Game.Objects.Transform>(owner) || !EntityManager.HasComponent<PrefabRef>(owner)) continue;
                float2 position = EntityManager.GetComponentData<Game.Objects.Transform>(owner).m_Position.xz;
                if (math.distance(position, sitePosition) > 0.5f ||
                    !prefabs.TryGetPrefab(EntityManager.GetComponentData<PrefabRef>(owner).m_Prefab, out PrefabBase prefab) ||
                    prefab.name != "Landfill01") continue;
                Require(m_Facility == Entity.Null, "Multiple landfill lots matched the guarded trial.");
                m_Facility = owner;
            }
            Require(m_Facility != Entity.Null, "The SouthMountainT trial landfill was not found.");

            if (m_Reload && File.Exists(Output("player-outward-smoke.txt")))
            {
                Require(m_Preparation.TryRead(m_Facility, out var savedOutwardProject), "The saved preparation project is missing.");
                m_WasteArea = savedOutwardProject.Area;
                m_PhysicalTerrain = World.GetExistingSystemManaged<TerrainSystem>();
                FocusSecondSitePlacement();
                m_CheckFrame = UTime.frameCount + 90;
                m_Step = Step.PlayerOutwardReload;
                return;
            }

            if (m_TimedTrial)
            {
                StartTimedPreparation();
                return;
            }

            if (m_Physical)
            {
                StartPhysicalEdge();
                return;
            }

            if (m_ResizeReload)
            {
                VerifyResizeReload();
                return;
            }

            if (m_ResizePreview)
            {
                StartResizeTrial();
                return;
            }

            if (m_WastePreview)
            {
                StartWasteSurface();
                return;
            }

            if (m_HandoffReload)
            {
                Require(m_Preparation.TryRead(m_Facility, out var ready) && ready.Phase == PreparationPhase.Ready &&
                    ready.Design == PreparationDesign.InnerRim && ready.Quote(ready.Design).RemainingUnits == 0 &&
                    File.ReadAllText(Output("ready-project.json")) == m_Preparation.ReadPanel(m_Facility),
                    "The recorded move or accepted quote differs on reload.");
                m_Before = ReadBasePatch();
                Require(m_Before.SequenceEqual(File.ReadAllBytes(Output("base-before.bin"))),
                    "The ready checkpoint terrain differs on reload.");
                Log($"HANDOFF_READY_RELOADED cut={-ready.CutWork / 10d:F3} rim={ready.RimWork / 10d:F3} interior={ready.InteriorWork / 10d:F3} rework={ready.AcceptedReworkEstimate:F2} baseExact=True");
                m_Step = Step.HandoffCapping;
                return;
            }

            if (m_Handoff)
            {
                Require(m_Preparation.TryRead(m_Facility, out var saved) && saved.Phase == PreparationPhase.Paused &&
                    saved.Design == PreparationDesign.InnerRim && saved.CutWork < 0 && saved.InteriorWork > 0 &&
                    saved.RimWork == 0 && saved.AcceptedReworkEstimate > 0, "The revised inner-rim project was not present.");
                Require(File.ReadAllText(Output("accepted-project.json")) == m_Preparation.ReadPanel(m_Facility),
                    "The starting project does not match the accepted revision.");
                m_Before = ReadBasePatch();
                Require(m_Before.SequenceEqual(File.ReadAllBytes(Output("base-before.bin"))),
                    "The starting base terrain does not match the earlier trial.");
                var quote = saved.Quote(saved.Design);
                Log($"HANDOFF_RESUME design={saved.Design} rev={saved.Revision} remaining={quote.RemainingUnits / 10d:F3} rework={saved.AcceptedReworkEstimate:F2} orderArea={quote.OutstandingArea:F5}");
                string resumed = m_Preparation.Execute(m_Facility, "resume", 0);
                Require(m_Preparation.TryRead(m_Facility, out var running) && running.Phase == PreparationPhase.Running, resumed);
                m_Deadline = DateTime.UtcNow.AddSeconds(100);
                m_Step = Step.HandoffProgress;
                m_Simulation.selectedSpeed = 1f;
                return;
            }

            if (m_Reload)
            {
                Require(m_Preparation.TryRead(m_Facility, out var saved) && saved.Phase == PreparationPhase.Paused &&
                    saved.Design == PreparationDesign.InnerRim && saved.CutWork < 0 && saved.InteriorWork > 0 &&
                    saved.RimWork == 0 && saved.AcceptedReworkEstimate > 0, "The saved revision or work ledger was lost.");
                Require(File.ReadAllText(Output("accepted-project.json")) == m_Preparation.ReadPanel(m_Facility),
                    "The survey, accepted grade, delivered stock or work ledger changed on reload.");
                Require(ReadBasePatch().SequenceEqual(File.ReadAllBytes(Output("base-before.bin"))),
                    "The native terrain differs on reload.");
                Log($"PREPARATION_RELOAD_VERIFIED design={saved.Design} rev={saved.Revision} placedM3={saved.InteriorWork / 10d:F3} acceptedRework={saved.AcceptedReworkEstimate:F2} baseExact=True");
                m_Preparation.Execute(m_Facility, "quote", (int)saved.Design);
                ShowPreparation();
                m_Deadline = DateTime.UtcNow.AddSeconds(45);
                m_Step = Step.ReloadReview;
                return;
            }

            m_Before = ReadBasePatch();
            File.WriteAllBytes(Output("base-before.bin"), m_Before);
            string response = m_Preparation.Execute(m_Facility, "survey", 0);
            Require(m_Preparation.TryRead(m_Facility, out var project), response);
            Log($"PREPARATION_SURVEY area={project.AreaM2:F3} waste={project.Waste} capacity={project.Capacity} outline={EntityManager.GetBuffer<LandfillPreparationOutline>(m_Facility).Length} cut={project.Cut} interior={project.Interior} rim={project.InnerRim}");
            File.WriteAllText(Output("surveyed-project.json"), m_Preparation.ReadPanel(m_Facility));
            response = m_Preparation.Execute(m_Facility, "accept", project.QuotedRevision);
            Require(m_Preparation.TryRead(m_Facility, out project) && project.Phase == PreparationPhase.Running, response);
            m_Deadline = DateTime.UtcNow.AddSeconds(75);
            m_Step = Step.Progress;
            m_Simulation.selectedSpeed = 1f;
        }

        private void UpdateWork()
        {
            Require(m_Preparation.TryRead(m_Facility, out var project), "The preparation project disappeared.");
            if (m_Step == Step.Progress)
            {
                if (project.InteriorWork < 24)
                {
                    Require(DateTime.UtcNow < m_Deadline, "Preparation did not advance in normal simulation.");
                    return;
                }

                m_Simulation.selectedSpeed = 0f;
                string response = m_Preparation.Execute(m_Facility, "pause", 0);
                Require(m_Preparation.TryRead(m_Facility, out project) && project.Phase == PreparationPhase.Paused, response);
                var continuing = project.Quote(project.Design);
                response = m_Preparation.Execute(m_Facility, "quote", (int)PreparationDesign.InnerRim);
                Require(m_Preparation.TryRead(m_Facility, out project) && project.QuotedRevision > 0 &&
                    project.QuotedDesign == PreparationDesign.InnerRim, response);
                var revised = project.Quote(PreparationDesign.InnerRim);
                Require(revised.ReworkUnits == project.InteriorWork && revised.ReworkCost > 0 &&
                    revised.StockArea > 0 && Math.Abs(revised.OutstandingArea - continuing.OutstandingArea) > 0.0001,
                    "The new quote did not retain deliveries, change cover quantities and price recorded rehandling.");
                Log($"PREPARATION_PAUSED design={project.Design} cutM3={-project.CutWork / 10d:F3} placedM3={project.InteriorWork / 10d:F3} recordedDelivery={project.DeliveryPercent}%");
                Log($"PREPARATION_QUOTE target={project.QuotedDesign} oldTopsoilToOrder={continuing.OutstandingArea * 0.25:F5} newTopsoilToOrder={revised.OutstandingArea * 0.25:F5} deliveredTopsoil={revised.StockArea * 0.25:F5} remainingWaste={revised.RemainingUnits / 10d:F3} reworkWaste={revised.ReworkUnits / 10d:F3} reworkCost={revised.ReworkCost:F2} continuingCost={continuing.EstimatedWorkCost:F2} revisedCost={revised.EstimatedWorkCost:F2}");
                File.WriteAllText(Output("paused-quote.json"), m_Preparation.ReadPanel(m_Facility));
                ShowPreparation();
                m_Deadline = DateTime.UtcNow.AddSeconds(40);
                m_Step = Step.Review;
                return;
            }

            Require(m_Simulation.selectedSpeed == 0f && project.Phase == PreparationPhase.Paused, "Review did not stay paused.");
            if (DateTime.UtcNow < m_Deadline) return;
            int token = project.QuotedRevision;
            int completed = project.InteriorWork;
            double expectedRework = project.Quote(project.QuotedDesign).ReworkCost;
            string accepted = m_Preparation.Execute(m_Facility, "accept", token);
            Require(m_Preparation.TryRead(m_Facility, out project) && project.Design == PreparationDesign.InnerRim &&
                project.InteriorWork == completed && project.CutWork == -completed && project.RimWork == 0 &&
                project.AcceptedReworkEstimate == expectedRework && project.QuotedRevision == 0, accepted);
            string repeated = m_Preparation.Execute(m_Facility, "accept", token);
            Require(repeated == "Review a current quote before confirming." &&
                m_Preparation.TryRead(m_Facility, out project) && project.AcceptedReworkEstimate == expectedRework,
                "The accepted quote could be replayed.");
            Require(ReadBasePatch().SequenceEqual(m_Before), "Simulated preparation changed native base terrain.");
            Log($"PREPARATION_ACCEPTED design={project.Design} rev={project.Revision} carriedWorkM3={project.InteriorWork / 10d:F3} acceptedRework={expectedRework:F2} replayRejected=True baseExact=True");
            File.WriteAllText(Output("accepted-project.json"), m_Preparation.ReadPanel(m_Facility));
            SaveCopy();
        }

        private void FinishRecordedMove()
        {
            Require(m_Preparation.TryRead(m_Facility, out var project), "The resuming project disappeared.");
            if (project.Phase != PreparationPhase.Ready)
            {
                Require(DateTime.UtcNow < m_Deadline, "The recorded move did not finish in normal simulation.");
                return;
            }

            m_Simulation.selectedSpeed = 0f;
            var quote = project.Quote(project.Design);
            Require(project.Design == PreparationDesign.InnerRim && project.RimWork == project.RimUnits &&
                project.CutWork == -project.RimUnits && project.InteriorWork == 0 && quote.RemainingUnits == 0,
                "The recorded move did not reach the accepted balanced design.");
            Require(ReadBasePatch().SequenceEqual(m_Before), "Finishing the simulated move changed native base terrain.");
            Log($"HANDOFF_READY cut={-project.CutWork / 10d:F3} interior={project.InteriorWork / 10d:F3} rim={project.RimWork / 10d:F3} remaining={quote.RemainingUnits / 10d:F3} topsoilToOrder={quote.OutstandingArea * 0.25d:F5} rework={project.AcceptedReworkEstimate:F2} baseExact=True");
            File.WriteAllText(Output("ready-project.json"), m_Preparation.ReadPanel(m_Facility));
            SaveCopy();
        }

        private void VerifyCappingHandoff()
        {
            var surface = World.GetExistingSystemManaged<LandfillSurfacePrototype>();
            var closure = World.GetExistingSystemManaged<LandfillClosureSystem>();
            Require(m_Preparation.TryRead(m_Facility, out var project) && m_Simulation.selectedSpeed == 0f &&
                project.Phase == PreparationPhase.Ready, "Capping verification must start from the paused ready project.");

            Require(closure.TryReadStorage(m_Facility, out long waste, out long capacity), "Native storage is unavailable.");
            if (waste < capacity)
            {
                surface.StartCappingTest(m_Facility, staged: true);
                Require(closure.GetPhase(m_Facility) == LandfillLifecyclePhase.Operating &&
                    surface.CappingStatus(m_Facility) == "The landfill is not full.",
                    "The ordinary under-capacity guard did not refuse capping as expected.");
                Log($"HANDOFF_NATIVE_REFUSAL waste={waste} capacity={capacity} reason={surface.CappingStatus(m_Facility)}");
                FillDisposableStorage(project.Area, capacity - waste);
                Require(closure.TryReadStorage(m_Facility, out long full, out long limit) && full == limit && limit == capacity,
                    "The temporary capping fixture did not reach native capacity.");
                Log($"HANDOFF_EPHEMERAL_FILL added={capacity - waste} final={full} checkpointPrecedesFixture=True");
            }

            surface.StartCappingTest(m_Facility, staged: true);
            Require(m_Preparation.TryRead(m_Facility, out var capped) &&
                closure.GetPhase(m_Facility) == LandfillLifecyclePhase.Capping && capped.CoverQueued &&
                capped.Revision == project.Revision && capped.AcceptedReworkEstimate == project.AcceptedReworkEstimate,
                surface.CappingStatus(m_Facility));
            var quote = project.Quote(project.Design);
            string estimate = surface.MaterialsEstimate(m_Facility);
            File.WriteAllText(Output("capping-materials.json"), estimate);
            Require(estimate.Contains(FormattableString.Invariant($"\"area\":{quote.CoverArea:R}")) &&
                estimate.Contains(FormattableString.Invariant($"\"creditedArea\":{quote.StockArea:R}")) &&
                estimate.Contains(FormattableString.Invariant($"\"orderArea\":{quote.OutstandingArea:R}")) &&
                estimate.Contains(FormattableString.Invariant($"\"reworkEstimate\":{project.AcceptedReworkEstimate:R}")),
                "Capping did not consume the recorded cover quote.");
            Require(ReadBasePatch().SequenceEqual(m_Before), "Starting the capping test changed native base terrain.");
            Log($"HANDOFF_CAPPING_VERIFIED phase={closure.GetPhase(m_Facility)} rev={project.Revision} area={quote.CoverArea:F5} creditArea={quote.StockArea:F5} topsoilToOrder={quote.OutstandingArea * 0.25d:F5} rework={project.AcceptedReworkEstimate:F2} coverQueued={capped.CoverQueued} baseExact=True");
            World.GetExistingSystemManaged<SelectedInfoUISystem>()?.Focus(m_Facility);
            LandfillManagementController.OpenTab("Capping");
            m_Deadline = DateTime.UtcNow.AddSeconds(40);
            m_Step = Step.HandoffReview;
        }

        private void FillDisposableStorage(Entity area, long deficit)
            => World.GetExistingSystemManaged<LandfillClosureSystem>().FillGarbageStorage(m_Facility, area, deficit);

        private void ShowPreparation()
        {
            World.GetExistingSystemManaged<SelectedInfoUISystem>()?.Focus(m_Facility);
            LandfillManagementController.OpenTab("Pre-capping");
        }

        private byte[] ReadBasePatch()
        {
            var terrain = World.GetExistingSystemManaged<TerrainSystem>();
            Require(SystemInfo.supportsAsyncGPUReadback && terrain.heightmap.graphicsFormat == GraphicsFormat.R16_UNorm,
                "Unexpected base terrain format.");
            // Bounds surround the surveyed landfill in native SouthMountainT heightmap coordinates.
            var request = AsyncGPUReadback.Request(terrain.heightmap, 0, 1990, 220, 1250, 330, 0, 1);
            request.WaitForCompletion();
            Require(!request.hasError, "Base terrain readback failed.");
            return request.GetData<byte>().ToArray();
        }

        private async void SaveCopy(bool secondSiteSetup = false)
        {
            m_Step = Step.Saving;
            try
            {
                string saveName = secondSiteSetup ? (m_CornerTrial ? "Landfill Corner - Larger Site Setup" : "Landfill Inward Grade - Site Setup") :
                    TestsPlateauFill ? (m_SavingFinishedCornerCap ? "Landfill Corner 4 - Plateau Grass Capped" : "Landfill Corner 4 - Plateau Topsoil Test") :
                    m_SavingCornerSeam ? "Landfill Corner 4 - Seam Pilot" :
                    m_SavingFinishedCornerCap ? (TestSeamsBeforeCapping ? "Landfill Corner 4 - Blended Grass Capped" : "Landfill Corner 4 - Grass Capped") :
                    m_CornerFinishCommit ? "Landfill Corner 4 - Surface and Fence" :
                    m_CornerTrial ? "Landfill Inward Grade - First Corners" :
                    m_SingleMoundTrial ? $"Landfill Inward Grade - Single {m_SingleMoundLayout}" :
                    m_RatioSecondSite ? "Landfill Inward Grade - Second Site" :
                    m_TimedTrial ? TimedSaveName : m_ShoulderTrial ? ShoulderTrialSaveName : m_FenceReplacement ? FenceSaveName :
                    m_Physical ? PhysicalSaveName : m_Handoff ? HandoffSaveName : SaveName;
                string destination = Output(saveName + ".cok");
                Require(!File.Exists(destination) && !File.Exists(destination + ".cid"), "Trial save already exists.");
                string staging = Directory.CreateDirectory(Output(m_TimedReload ? "native-save-staging-complete" : "native-save-staging")).FullName;
                using ILocalAssetDatabase database = AssetDatabase.GetTransient(0L, staging);
                SaveInfo meta = World.GetExistingSystemManaged<MenuUISystem>().GetSaveInfo(autoSave: false);
                meta.lastModified = DateTime.Now;
                meta.sessionGuid = Guid.NewGuid();
                AssetDataPath path = saveName;
                SaveGameData data = database.AddAsset<SaveGameData>(path);
                Context context = new Context(Purpose.SaveGame, Game.Version.current, data.id.guid);
                var prefabs = World.GetExistingSystemManaged<PrefabSystem>();
                var prepare = typeof(PrefabSystem).GetMethod("SavePrefabAssets", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                object[] args = { database, meta.prefabReferences, context };
                meta.prefabReferences = (PrefabAsset[])prepare.Invoke(prefabs, args);
                var serializer = World.GetExistingSystemManaged<SaveGameSystem>();
                serializer.context = (Context)args[2];
                serializer.stream = data.GetWriteStream();
                if ((m_CornerFinishCommit || m_SavingFinishedCornerCap || m_SavingCornerSeam) && File.Exists(Output("spool-save-buffers.txt")))
                {
                    using var taxis = GetEntityQuery(ComponentType.ReadOnly<TaxiRequest>());
                    Log($"DISPOSABLE_SAVE_SPOOL_START taxiRequests={taxis.CalculateEntityCount()}");
                    using var spool = new LandfillDisposableSaveBuffers(Output("native-save-buffer-spool"));
                    await serializer.RunOnce();
                    Require(spool.Complete, "The disposable save did not consume every spooled buffer.");
                    Log($"DISPOSABLE_SAVE_SPOOL_COMPLETE {spool.Summary}");
                }
                else await serializer.RunOnce();
                string[] prerequisites = serializer.referencedContent.ToArray().Select(prefabs.GetPrefabName).ToArray();
                meta.contentPrerequisites = prerequisites.Length == 0 ? null : prerequisites;
                meta.saveGameData = data;
                SaveGameMetadata metadata = database.AddAsset<SaveGameMetadata>(path);
                metadata.target = meta;
                metadata.Save();
                using (var stream = new FileStream(destination, FileMode.CreateNew, FileAccess.ReadWrite))
                using (var writer = new ZipPackageWriter(stream))
                    foreach (IAssetData asset in database.GetAssets<IAssetData>()) writer.Add(asset);
                File.WriteAllText(destination + ".cid", Guid.NewGuid().ToString("N"));
                string idFile = secondSiteSetup ? "setup-id.txt" :
                    m_TimedReload ? "completed-id.txt" : m_ShoulderCompare ? $"saved-id-{m_ShoulderLayer}.txt" : "saved-id.txt";
                File.WriteAllText(Output(idFile), metadata.id.guid.ToString());
                Log($"SAVE_COMPLETE id={metadata.id.guid} bytes={new FileInfo(destination).Length}");
                if (secondSiteSetup)
                {
                    if (m_CornerEnlarge) StartTimedPreparation();
                    else Setup();
                    return;
                }
                if (m_SavingCornerSeam) Finish("CORNER_SEAM_PILOT_SAVED");
                else if (m_SavingFinishedCornerCap) Finish("CORNER_GRASS_CAP_SAVED");
                else if (m_CornerFinishCommit) Finish("CORNER_FINISH_PLACEMENT_SAVED");
                else if (m_CornerTrial) Finish("CORNER_GRADE_COMPLETE");
                else if (m_SingleMoundTrial) Finish("SINGLE_MOUND_GRADE_COMPLETE");
                else if (m_TimedTrial) Finish(m_TimedRatio ? "TIMED_RATIO_CAP_COMPLETE" : m_TimedButton ? "TIMED_PRECAP_BUTTON_COMPLETE" :
                    m_TimedReload ? "TIMED_PRECAP_COMPLETE" : "TIMED_PRECAP_MIDPOINT");
                else if (m_ShoulderCompare && m_ShoulderLayer == SurfaceLayer.Above) SaveBelowComparison();
                else if (m_Handoff) m_Step = Step.HandoffCapping;
                else Finish("APPLY_COMPLETE");
            }
            catch (Exception error)
            {
                Log($"SAVE_ERROR {error}");
                if (m_Physical && !m_PhysicalReload) RollbackPhysical();
                Finish("NO_VERIFIED_SAVE");
            }
        }

        private string Output(string name) => Path.Combine(m_Directory, name);
        private static void Require(bool valid, string message)
        {
            if (!valid) throw new InvalidOperationException(message);
        }

        private void Log(FormattableString message) => File.AppendAllText(Output("runtime.log"),
            DateTimeOffset.Now.ToString("o") + " " + message.ToString(System.Globalization.CultureInfo.InvariantCulture) + Environment.NewLine);

        private void Finish(string result)
        {
            m_Step = Step.Off;
            Log($"RESULT {result}");
            Application.Quit();
        }
    }
}
#endif
