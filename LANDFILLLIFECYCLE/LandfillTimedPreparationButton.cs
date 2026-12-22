#if LANDFILL_PREPARATION_TRIAL
using System;
using System.IO;
using System.Linq;
using Game.Common;
using Game.Areas;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    public sealed partial class LandfillPreparationTrial
    {
        internal bool UsesTimedButton(Entity site) => m_TimedButton && !m_PlayerOutwardSmoke &&
            m_Loaded && site != Entity.Null && site == m_Facility;

        internal bool TimedButtonRunning(Entity site) => UsesTimedButton(site) &&
            m_Step != Step.TimedButtonWaiting && m_Step != Step.RatioCancellationReview &&
            m_Step != Step.RatioCoverRetryWaiting;

        internal string BeginApprovedTimedPreparation(string approved)
        {
            if (m_Step == Step.RatioCancellationReview || m_Step == Step.RatioCoverRetryWaiting)
                return ResumeVerifiedRatioCover(approved);
            if (m_Step != Step.TimedButtonWaiting || EntityManager.HasComponent<LandfillTimedPreparation>(m_Facility))
                return "This landfill already has timed preparation work.";
            if (!m_Preparation.TryPrepareGradingDraft(m_Facility, approved, out var draft, out string error))
                return error;
            if (!string.Equals(approved, m_Preparation.ReadGradingDraft(m_Facility), StringComparison.Ordinal))
                return "The saved grading choices changed after the review.";
            int sections = 0;
            int ratioSections = 0;
            bool mixed = IsMixedCornerTrial && IsMixedCornerDraft(draft);
            if (HasEditorEarthworkPlan && (!mixed || approved != File.ReadLines(Output(EditorEarthworkPlan)).First()))
                return "The saved grading design changed. Approve the current plan again.";
            for (int index = 0; index < draft.Choices.Length; index += 3)
            {
                if (draft.Choices[index] == 0) continue;
                int receiverAndRange = draft.Choices[index + 2];
                if (LandfillPreparationSystem.DraftRatio(draft.Choices[index + 1]) > 0)
                {
                    if (draft.Choices[index] != 3 && !mixed)
                        return $"Edge {index / 3 + 1} needs a saved inward grade for this physical preview.";
                    ratioSections++;
                }
                else if (draft.Choices[index] != 2 || draft.Choices[index + 1] != 1 ||
                    receiverAndRange % 6 != 2 || receiverAndRange / 6 == 0)
                    return $"Edge {index / 3 + 1} must use an explicit 16 m outward subsection with the near receiver in this timed preview.";
                sections++;
            }
            bool adjacentInward = m_AdjacentCornerTrial && TryReadAdjacentInwardEdges(draft, out _, out _);
            bool perimeterInward = m_PerimeterCornerTrial && IsWholeInwardPerimeter(draft);
            if (!adjacentInward && !perimeterInward && !mixed &&
                (sections == 0 || sections > TimedSectionCount || ratioSections > 0 && sections != 1))
                return "This preview builds inward subsections on one edge or up to two fixed outward sections.";
            if (m_Simulation.selectedSpeed != 0f)
                return "Pause the disposable city before beginning the timed preparation test.";
            if (EntityManager.HasBuffer<LandfillCornerFinish>(m_Facility) &&
                EntityManager.GetBuffer<LandfillCornerFinish>(m_Facility, true).Length != 0)
            {
                if (!mixed || EntityManager.GetBuffer<LandfillCornerFinish>(m_Facility, true).Length != 1)
                    return "This physical preview supports one exterior corner finish on an approved mixed grading plan.";
                m_ApprovedCornerFinish = true;
            }

            m_ApprovedTimedDraft = draft;
            m_TimedRatio = ratioSections > 0;
            File.WriteAllText(Output("accepted-grading-draft.txt"), approved);
            // Let the default tool retire its selection preview before taking over for surface placement.
            World.GetExistingSystemManaged<LandfillLifecycleUISystem>()?.KeepTimedManagementSite(m_Facility);
            World.GetExistingSystemManaged<ToolSystem>().selected = Entity.Null;
            TimedButtonStatus = "Engineers approved the saved edge choices. Verifying the physical work area.";
            m_Deadline = DateTime.UtcNow.AddSeconds(30);
            m_Step = Step.TimedSurvey;
            int extra = EntityManager.HasBuffer<LandfillGradingSubsection>(m_Facility) ?
                EntityManager.GetBuffer<LandfillGradingSubsection>(m_Facility, true).Length : 0;
            Log($"TIMED_BUTTON_APPROVED survey={draft.Survey} sections={sections + extra}");
            return "";
        }

        private bool TryPauseTimedPreflight(Exception error)
        {
            if (IsMixedCornerTrial && !HasEditorEarthworkPlan) return false;
            if (!m_TimedButton || m_Step != Step.TimedSurvey ||
                EntityManager.HasComponent<LandfillTimedPreparation>(m_Facility)) return false;
            string cause = error is InvalidOperationException ? error.Message.TrimEnd('.') : "The approved work could not be verified";
            TimedButtonStatus = $"Engineers paused Pre-capping. {cause}. Review the grading plan and try Begin pre-capping again.";
            World.GetExistingSystemManaged<LandfillLifecycleUISystem>()?.ReportTimedPreparationFailure(m_Facility, TimedButtonStatus);
            m_Step = Step.TimedButtonWaiting;
            return true;
        }

        private void PrepareTimedButtonTrial()
        {
            // The fixture is still preparing the site. No grading work is active during its initial fill.
            m_Step = Step.TimedButtonWaiting;
            var closure = World.GetExistingSystemManaged<LandfillClosureSystem>();
            Require(closure.TryReadStorage(m_Facility, out long waste, out long capacity),
                "The disposable landfill does not have readable storage.");
            long target = m_PerimeterCornerTrial && !FullCornerCapacity ? capacity * 40 / 100 : capacity;
            if (m_PerimeterCornerTrial)
                Log($"PERIMETER_TEST_FILL oldWaste={waste} targetWaste={target} capacity={capacity}");
            if (waste < target)
            {
                FillTimedStorageAndRefresh(target - waste, TimedRefreshTarget.Survey);
                return;
            }
            SurveyTimedButtonTrial();
        }

        private void SurveyTimedButtonTrial()
        {
            m_PlayerOutwardSmoke = File.Exists(Output("player-outward-smoke.txt"));
            m_PlayerOutwardHandoff = false;
            bool liveSurvey = m_RatioSecondSite || m_SingleMoundTrial;
            string surveyed = m_Preparation.Execute(m_Facility, liveSurvey ? "physical-survey" : "survey", 0);
            Require(m_Preparation.TryRead(m_Facility, out var project), surveyed);
            var outline = EntityManager.GetBuffer<LandfillPreparationOutline>(m_Facility, true);
            if (FullCornerCapacity)
            {
                var closure = World.GetExistingSystemManaged<LandfillClosureSystem>();
                Require(closure.TryReadStorage(m_Facility, out long amount, out long capacity) && amount == capacity,
                    "The full-capacity survey requires exactly full native storage.");
                Log($"FULL_CORNER_SURVEY_STORAGE waste={amount} capacity={capacity}");
            }
            if (liveSurvey)
            {
                Require(project.Phase == PreparationPhase.Surveyed, "The second-site trial needs an unstarted preparation project.");
                Require(m_Preparation.QueuePlatSurvey(m_Facility), "The second-site plat survey could not start.");
                World.GetExistingSystemManaged<ToolSystem>().selected = m_Facility;
                ShowPreparation();
                Log($"SECOND_SITE_READY capacity={project.Capacity} edges={outline.Length} draft={m_Preparation.ReadGradingDraft(m_Facility)}");
                m_Step = Step.TimedButtonWaiting;
                return;
            }
            Require(outline.Length == 13 && math.distance(outline[9].Position.xz, new float2(233.0491f, -1722.763f)) < .5f &&
                math.distance(outline[10].Position.xz, new float2(-83.37012f, -1718.5266f)) < .5f,
                "The approved two-edge fixture no longer matches the surveyed SouthMountainT outline.");
            var values = new int[outline.Length * 3];
            for (int index = 0; index < outline.Length; index++) values[index * 3 + 1] = 1;
            PutTimedFixtureChoice(values, 9, 34, 37);
            if (!m_TimedRatioFixture && !m_TimedRatioQuote) PutTimedFixtureChoice(values, 10, 0, 4);
            string signature = m_Preparation.ReadGradingDraft(m_Facility).Split(':')[0];
            string fixture = m_TimedRatioReplay ? File.ReadAllText(Output("retry-grading-draft.txt")).Trim() :
                signature + ":" + string.Join(",", values);
            Require(m_Preparation.TryPrepareGradingDraft(m_Facility, fixture,
                out var draft, out var mounds, out string draftError), draftError);
            EntityManager.AddComponentData(m_Facility, draft);
            if (mounds.Length > 0)
            {
                var saved = EntityManager.AddBuffer<LandfillGradingMound>(m_Facility);
                foreach (var mound in mounds) saved.Add(mound);
            }
            Require(project.Phase == PreparationPhase.Surveyed, "The button fixture must start before preparation work.");
            World.GetExistingSystemManaged<ToolSystem>().selected = m_Facility;
            ShowPreparation();
            Log($"TIMED_BUTTON_WAITING capacity={project.Capacity} draft={m_Preparation.ReadGradingDraft(m_Facility)}");
            m_Step = Step.TimedButtonWaiting;
            if (m_TimedRatioQuote) StartRatioQuote();
        }

        private static void PutTimedFixtureChoice(int[] values, int edge, int from, int to)
        {
            values[edge * 3] = 2;
            values[edge * 3 + 1] = 1;
            values[edge * 3 + 2] = (from + 512 * to) * 6 + 2;
        }

        private bool TimedSurfaceToolReady()
        {
            Require(m_ShoulderTools.activeTool == m_ShoulderTool && m_Simulation.selectedSpeed == 0f,
                "The surface tool or simulation was changed during timed placement.");
            Require(DateTime.UtcNow < m_TimedClockDeadline, "The selection preview did not clear for timed surface placement.");
            var surface = World.GetExistingSystemManaged<LandfillSurfacePrototype>();
            Require(surface.NoCompetingTimedDefinitions(Entity.Null, allowActiveSelections: true),
                "A pending edit blocked the timed surface placement.");
            if (!surface.NoCompetingTimedDefinitions(Entity.Null, allowActiveSelections: false)) return false;

            var previews = GetEntityQuery(ComponentType.ReadOnly<Temp>(), ComponentType.Exclude<Deleted>());
            if (previews.IsEmptyIgnoreFilter) return true;
            using var copies = previews.ToComponentDataArray<Temp>(Allocator.Temp);
            const TempFlags selectionFlags = TempFlags.Select | TempFlags.Parent | TempFlags.SubDetail |
                TempFlags.Essential | TempFlags.IsLast | TempFlags.Hidden;
            foreach (var copy in copies)
                Require(copy.m_Original != Entity.Null && (copy.m_Flags & ~selectionFlags) == 0,
                    "A temporary editing preview blocked the timed surface placement.");
            m_ShoulderTool.Next = ApplyMode.Clear;
            return false;
        }
    }
}
#endif
