using System;
using System.Collections.Generic;
using System.Text;
using Colossal.Serialization.Entities;
using Game;
using Game.Common;
using Game.SceneFlow;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    public sealed partial class LandfillPreparationSystem : GameSystemBase
    {
        private const uint TicksPerUnit = 15;
        private EntityQuery m_Running;
        private SimulationSystem m_Simulation;
        private LandfillClosureSystem m_Closure;
        private LandfillSurfacePrototype m_Surface;
        private uint m_LastFrame;
        private bool m_ClockReady;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Running = GetEntityQuery(ComponentType.ReadWrite<LandfillPreparationProject>(),
                ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            m_RegradeJobs = GetEntityQuery(ComponentType.ReadWrite<LandfillRegradeWork>(),
                ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            m_Simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            m_Closure = World.GetOrCreateSystemManaged<LandfillClosureSystem>();
            m_Surface = World.GetOrCreateSystemManaged<LandfillSurfacePrototype>();
        }

        protected override void OnGameLoaded(Context context)
        {
            m_ClockReady = false;
            m_GradingProfileSite = Entity.Null;
            m_RegradeSurvey = m_RegradeResultSite = Entity.Null;
            m_RegradeSurveyComplete = false;
        }

        protected override void OnDestroy()
        {
            ResetPlatSurvey();
            base.OnDestroy();
        }

        protected override void OnUpdate()
        {
            CheckParkFillHeights();
            uint frame = m_Simulation.frameIndex;
            uint elapsed = m_ClockReady ? unchecked(frame - m_LastFrame) : 0;
            m_LastFrame = frame;
            m_ClockReady = true;
            AdvanceRegrade(m_Simulation.selectedSpeed > 0 ? elapsed : 0);
            if (elapsed == 0 || m_Simulation.selectedSpeed <= 0) return;
            using var sites = m_Running.ToEntityArray(Allocator.Temp);
            foreach (Entity facility in sites)
            {
                var project = EntityManager.GetComponentData<LandfillPreparationProject>(facility);
                if (project.Phase != PreparationPhase.Running || m_Closure.GetPhase(facility) != LandfillLifecyclePhase.Operating)
                    continue;
                ulong ticks = (ulong)elapsed + project.WorkRemainder;
                project.WorkRemainder = (uint)(ticks % TicksPerUnit);
                project.Advance((int)Math.Min(ticks / TicksPerUnit, int.MaxValue));
                EntityManager.SetComponentData(facility, project);
            }
        }

        internal bool TryRead(Entity facility, out LandfillPreparationProject project)
        {
            project = default;
            if (facility == Entity.Null || !EntityManager.Exists(facility) ||
                !EntityManager.HasComponent<LandfillPreparationProject>(facility)) return false;
            project = EntityManager.GetComponentData<LandfillPreparationProject>(facility);
            return true;
        }

        internal string Execute(Entity facility, string action, int value)
        {
            if (GameManager.instance?.gameMode != GameMode.Game || GameManager.instance.isGameLoading ||
                !m_Closure.IsLandfill(facility) || m_Surface.MaintenanceLocksWork ||
                m_Closure.GetPhase(facility) != LandfillLifecyclePhase.Operating || m_Surface.HasCappingPlan(facility) ||
                EntityManager.HasComponent<LandfillRegradeWork>(facility))
                return "Select an operating landfill before starting or revising preparation.";

            try
            {
                if (!m_Closure.TryReadStorage(facility, out long waste, out long capacity))
                    return "Live landfill storage is unavailable.";
                if (action == "survey" || action == "physical-survey")
                    return Survey(facility, waste, capacity, includeModelReceivers: action == "survey");
                if (waste < capacity) return "Grading requires a full operating landfill.";
                if (!TryRead(facility, out var project) || project.CoverQueued)
                    return "Survey the landfill before planning preparation.";
                string result;
                switch (action)
                {
                    case "quote":
                        if (project.Phase != PreparationPhase.Paused && project.Phase != PreparationPhase.Surveyed)
                            return "Pause preparation before changing the design.";
                        if (value < (int)PreparationDesign.KeepGrade || value > (int)PreparationDesign.InnerRim)
                            return "Choose a surveyed grading design.";
                        if (value == (int)PreparationDesign.Interior && project.InteriorUnits == 0)
                            return "The survey found no clear interior receiving spot for this blend.";
                        if (value == (int)PreparationDesign.InnerRim && project.RimUnits == 0)
                            return "The survey found no clear inner-rim receiving spot for this blend.";
                        project.QuotedDesign = (PreparationDesign)value;
                        project.QuotedRevision = ++project.Revision;
                        result = "Material and rework quote updated from recorded project work.";
                        break;
                    case "accept":
                        if (project.Phase != PreparationPhase.Surveyed && project.Phase != PreparationPhase.Paused ||
                            value == 0 || project.QuotedRevision != value || project.Revision != value)
                            return "Review a current quote before confirming.";
                        if (project.Phase == PreparationPhase.Surveyed &&
                            (capacity != project.Capacity || !SurveyOutlineMatches(facility, project.Area)))
                            return "The landfill outline or capacity changed. Resurvey before starting preparation.";
                        var quote = project.Quote(project.QuotedDesign);
                        bool starting = project.Phase == PreparationPhase.Surveyed;
                        project.Design = project.QuotedDesign;
                        project.AcceptedReworkEstimate = quote.ReworkCost;
                        project.QuotedRevision = 0;
                        project.Revision++;
                        project.Phase = quote.RemainingUnits == 0 ? PreparationPhase.Ready :
                            starting ? PreparationPhase.Running : PreparationPhase.Paused;
                        result = starting ? "Preparation design recorded." : "Revised design recorded. Resume when ready.";
                        Mod.log.Info(FormattableString.Invariant(
                            $"PREPARATION ACCEPT site={facility} rev={project.Revision} design={project.Design} remainingM3={quote.RemainingUnits / 10d:F3} reworkM3={quote.ReworkUnits / 10d:F3} reworkCost={quote.ReworkCost:F2}"));
                        break;
                    case "pause":
                        if (project.Phase != PreparationPhase.Running && project.Phase != PreparationPhase.Ready)
                            return "Start a design before pausing it.";
                        project.Phase = PreparationPhase.Paused;
                        project.QuotedDesign = project.Design;
                        project.QuotedRevision = ++project.Revision;
                        result = "Preparation paused. Select a layout to quote changes.";
                        break;
                    case "resume":
                        if (project.Phase != PreparationPhase.Paused) return "Preparation is not paused.";
                        project.Revision++;
                        project.QuotedRevision = 0;
                        project.Phase = project.Quote(project.Design).RemainingUnits == 0
                            ? PreparationPhase.Ready : PreparationPhase.Running;
                        result = project.Phase == PreparationPhase.Ready ? "Preparation is ready for cover." : "Preparation resumed.";
                        break;
                    default:
                        return "Unknown preparation action.";
                }
                EntityManager.SetComponentData(facility, project);
                return result;
            }
            catch (InvalidOperationException error) { return error.Message; }
        }

        private bool SurveyOutlineMatches(Entity facility, Entity area)
        {
            if (!EntityManager.HasBuffer<LandfillPreparationOutline>(facility)) return false;
            var nodes = EntityManager.GetBuffer<LandfillPreparationOutline>(facility, true);
            var outline = new List<float3>(nodes.Length);
            foreach (var node in nodes) outline.Add(node.Position);
            return m_Surface.PreparationOutlineMatches(facility, area, outline);
        }

        internal bool NeedsPreparationSurvey(Entity facility)
        {
            if (!TryRead(facility, out var project)) return true;
            return project.Phase == PreparationPhase.Surveyed &&
                (!EntityManager.HasBuffer<LandfillGradingProfile>(facility) ||
                !SurveyOutlineMatches(facility, project.Area) ||
                (m_Closure.TryReadStorage(facility, out _, out long capacity) && capacity != project.Capacity));
        }

        private string Survey(Entity facility, long waste, long capacity, bool includeModelReceivers)
        {
            bool exists = TryRead(facility, out var existing);
            if (exists && existing.Phase != PreparationPhase.Surveyed)
                return "This project's survey is already recorded. Pause and revise to use its work history.";
            var ring = m_Surface.ReadGradingPolygon(facility, out Entity area);
            var project = new LandfillPreparationProject
            {
                Area = area, Waste = waste, Capacity = capacity, AreaM2 = m_Surface.ConversionArea(facility),
                Revision = exists ? existing.Revision + 1 : 1,
                AcceptedReworkEstimate = exists ? existing.AcceptedReworkEstimate : 0
            };
            if (project.AreaM2 <= 0f) return "The landfill's plan area could not be surveyed.";
            if (includeModelReceivers) ReadPreparationDesigns(area, ring, ref project);
            project.QuotedDesign = project.InteriorUnits > 0 ? PreparationDesign.Interior :
                project.RimUnits > 0 ? PreparationDesign.InnerRim : PreparationDesign.KeepGrade;
            project.QuotedRevision = project.Revision;
            if (exists) EntityManager.SetComponentData(facility, project);
            else EntityManager.AddComponentData(facility, project);
            var outline = EntityManager.HasBuffer<LandfillPreparationOutline>(facility)
                ? EntityManager.GetBuffer<LandfillPreparationOutline>(facility)
                : EntityManager.AddBuffer<LandfillPreparationOutline>(facility);
            outline.Clear();
            foreach (var point in ring) outline.Add(new LandfillPreparationOutline { Position = point });
            SurveyGradingProfiles(facility, ring);
            Mod.log.Info(FormattableString.Invariant(
                $"PREPARATION SURVEY site={facility} revision={project.Revision} vertices={ring.Count} area={project.AreaM2:R} waste={waste} capacity={capacity} interiorReceiver={project.InteriorUnits > 0} innerRimReceiver={project.RimUnits > 0}"));
            return "Landfill outline recorded. Check the plat survey status before choosing a grade.";
        }

        internal bool CanStartCover(Entity facility) =>
            !EntityManager.HasComponent<LandfillRegradeWork>(facility) &&
            (!TryRead(facility, out var project) || project.Phase == PreparationPhase.Ready && !project.CoverQueued);

        internal bool CanStartDevelopmentCover(Entity facility)
        {
            if (EntityManager.HasComponent<LandfillOutwardConstructionWork>(facility) ||
                EntityManager.HasComponent<LandfillRegradeWork>(facility)) return false;
#if LANDFILL_PREPARATION_TRIAL
            if (World.GetExistingSystemManaged<LandfillPreparationTrial>()?.TimedButtonRunning(facility) == true) return false;
#endif
            return !TryRead(facility, out var project) || project.Phase == PreparationPhase.Surveyed ||
                project.Phase == PreparationPhase.Ready && !project.CoverQueued;
        }

        internal void SetCoverQueued(Entity facility, bool queued)
        {
            if (!TryRead(facility, out var project) || project.Phase != PreparationPhase.Ready) return;
            project.CoverQueued = queued;
            EntityManager.SetComponentData(facility, project);
        }

        internal void RecordCoverStarted(Entity facility)
        {
            if (!TryRead(facility, out var project) || !project.CoverQueued) return;
            project.Phase = PreparationPhase.Committed;
            project.CoverQueued = false;
            EntityManager.SetComponentData(facility, project);
        }

        internal void RecordCoverCancelled(Entity facility, bool aborted)
        {
            if (!TryRead(facility, out var project) ||
                (project.Phase != PreparationPhase.Ready && project.Phase != PreparationPhase.Committed)) return;
            bool reopen = aborted && project.Design == PreparationDesign.KeepGrade &&
                project.CutWork == 0 && project.InteriorWork == 0 && project.RimWork == 0 &&
                PlayerOutwardCellCount(facility) == 0 && IsUnchangedGradeDraft(facility) &&
                !EntityManager.HasBuffer<LandfillCornerFenceHold>(project.Area);
            project.Phase = reopen ? PreparationPhase.Surveyed : PreparationPhase.Ready;
            if (reopen)
            {
                project.QuotedRevision = 0;
                Mod.log.Info($"GRADING_REOPENED facility={facility} unchanged=True");
            }
            project.CoverQueued = false;
            EntityManager.SetComponentData(facility, project);
        }

        internal string ReadPanel(Entity facility)
        {
            if (!TryRead(facility, out var p) || !EntityManager.HasBuffer<LandfillPreparationOutline>(facility))
                return "";
            var quote = p.Quote(p.QuotedRevision == 0 ? p.Design : p.QuotedDesign);
            var continuing = p.Quote(p.Design);
            var output = new StringBuilder(FormattableString.Invariant(
                $"{{\"phase\":{(int)p.Phase},\"design\":{(int)p.Design},\"proposed\":{(int)p.QuotedDesign},\"token\":{p.QuotedRevision},\"queued\":{(p.CoverQueued ? "true" : "false")},\"area\":{p.AreaM2},\"waste\":{p.Waste},\"capacity\":{p.Capacity},\"moved\":{-p.CutWork / 10d},\"remaining\":{quote.RemainingUnits / 10d},\"rework\":{quote.ReworkUnits / 10d},\"cost\":{quote.EstimatedWorkCost},\"reworkCost\":{quote.ReworkCost},\"continuingCost\":{continuing.EstimatedWorkCost},\"acceptedRework\":{p.AcceptedReworkEstimate},\"coverArea\":{quote.CoverArea},\"stockArea\":{quote.StockArea},\"orderArea\":{quote.OutstandingArea},\"outline\":["));
            var outline = EntityManager.GetBuffer<LandfillPreparationOutline>(facility, true);
            for (int i = 0; i < outline.Length; i++)
            {
                if (i != 0) output.Append(',');
                AppendPoint(output, outline[i].Position);
            }
            output.Append("],\"cells\":[");
            AppendPoint(output, p.Cut);
            output.Append(',');
            AppendPoint(output, p.Interior);
            output.Append(',');
            AppendPoint(output, p.InnerRim);
            return output.Append("],\"interiorAvailable\":").Append(p.InteriorUnits > 0 ? "true" : "false")
                .Append(",\"rimAvailable\":").Append(p.RimUnits > 0 ? "true" : "false")
                .Append('}').ToString();
        }

        private static void AppendPoint(StringBuilder output, float3 point) =>
            output.Append(FormattableString.Invariant($"[{point.x:R},{point.z:R},{point.y:R}]"));
    }
}
