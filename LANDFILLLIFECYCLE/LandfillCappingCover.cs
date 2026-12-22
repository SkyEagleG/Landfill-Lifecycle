using System;
using Colossal.Serialization.Entities;
using Game.Tools;
using Game.Simulation;
using Game.Prefabs;
using Unity.Entities;

namespace LANDFILLLIFECYCLE
{
    // Only a cover confirmed by the native transaction is associated with this plan.
    public struct LandfillCappingPlan : IComponentData, ISerializable
    {
        public Entity Cover;

        public void Serialize<T>(T writer) where T : IWriter => writer.Write(Cover);
        public void Deserialize<T>(T reader) where T : IReader => reader.Read(out Cover);
    }

    public struct LandfillWaitForTools : IComponentData, ISerializable
    {
        public bool Enabled;
        public void Serialize<T>(T w) where T:IWriter => w.Write(Enabled);
        public void Deserialize<T>(T r) where T:IReader => r.Read(out Enabled);
    }

    public partial class LandfillSurfacePrototype
    {
        private double m_BackgroundDeadline;
        internal bool WaitForTools(Entity site) => site!=Entity.Null && EM.HasComponent<LandfillWaitForTools>(site) &&
            EM.GetComponentData<LandfillWaitForTools>(site).Enabled;
        private double ToolAllowance(Entity site)=>WaitForTools(site)?120d:StageStartWaitSeconds;
        internal void ToggleToolWait(Entity site)
        {
            if(!InGame || site==Entity.Null || !FacilityData(site,out _))return;
            if(WaitForTools(site))EM.RemoveComponent<LandfillWaitForTools>(site);
            else EM.AddComponentData(site,new LandfillWaitForTools{Enabled=true});
            if(site==m_CappingFacility){
                m_BackgroundDeadline=m_ClosureWaitDeadline=0;
                if(m_Command==4 && m_Request==site)
                    m_StageStartDeadline=UnityEngine.Time.realtimeSinceStartupAsDouble+ToolAllowance(site);
            }
            Mod.log.Info($"CAP_WAIT_FOR_TOOLS site={site} enabled={WaitForTools(site)}");
        }
        internal const uint CappingDelayTicks = 20 * CoverStageClock.TicksPerSecond;
        private const uint AbortWindowTicks = 20 * CoverStageClock.TicksPerSecond;
        private enum CappingStep { None, BeforeCover, PropReview, Starting, Swapping, BeforeClosure }
        private enum CappingCancellation { None, Abort, Reset, Recovery, Regrade }
        private readonly CoverStageClock m_CappingClock = new CoverStageClock();
        private readonly CoverStageClock m_CappingAbortClock = new CoverStageClock();
        private readonly CoverStageClock m_CapDeliveryClock = new CoverStageClock();
        private const int MinimumCapDeliveryPercent = 50;
        private const uint CapOrderTicks = 15 * CoverStageClock.TicksPerSecond;
        private const uint CapFirstDeliveryTicks = 10 * CoverStageClock.TicksPerSecond;
        private bool m_CapApplicationStarted;
        private LandfillClosureSystem m_Closure;
        private Entity m_CappingFacility, m_CappingResultFacility;
        private CappingStep m_CappingStep;
        private bool m_CappingStaged, m_PreCappingNoticePending;
        private bool m_ClearCappingProps;
        private const int PropReviewSeconds = 120;
        private const int PropReviewWarningSeconds = 20;
        private LandfillPropReview m_PropReview;
        private double m_PropReviewDeadline;
        private bool m_PropReviewComplete, m_RemoveCappingPlaceholders, m_RemoveCappingModdedProps;
        private bool m_PropReviewWarningSent;
        private uint m_CappingTimeScale = 1;
        private LifecycleInputLevel m_CappingInputs;
        private uint CappingDelay => StageDuration(0);

        internal int CappingInputLevel(Entity facility) => (int)(facility == m_CappingFacility &&
            m_CappingStep != CappingStep.None ? m_CappingInputs : LandfillWorkPolicy.CurrentInputs);
        private CappingCancellation m_CappingCancellation;
        private double m_AbortRemovalDeadline, m_ClosureWaitDeadline;
        private bool m_ClosureRetryPending;
        private string m_CappingResult = "";
        private string m_CappingMaterialsEstimate = "";

        private string EstimateCappingMaterials(Entity facility, double surveyedArea) =>
            TryReadPreparedCoverEstimate(facility, out string prepared) ? prepared : FormatMaterialEstimate(surveyedArea);

        private bool TryReadPreparedCoverEstimate(Entity facility, out string estimate)
        {
            estimate = "";
            var preparation = World.GetExistingSystemManaged<LandfillPreparationSystem>();
            if (preparation == null || !HasCappingPlan(facility) || !preparation.TryRead(facility, out var project) ||
                (!project.CoverQueued && project.Phase != PreparationPhase.Committed))
                return false;

            var quote = project.Quote(project.Design);
            if (quote.RemainingUnits != 0) return false;
            double credited = Math.Min(quote.CoverArea, quote.StockArea);
            string area = FormattableString.Invariant($"\"area\":{quote.CoverArea:R},\"nativeArea\":{project.AreaM2:R}");
            string grading = "";
#if LANDFILL_PREPARATION_TRIAL
            if (EM.HasComponent<LandfillTimedPreparation>(facility) &&
                EM.GetComponentData<LandfillTimedPreparation>(facility).Stage == TimedPreparationStage.Graded &&
                EM.HasComponent<LandfillPreparationDraft>(facility) && EM.HasBuffer<LandfillGradingMound>(facility))
            {
                var choices = EM.GetComponentData<LandfillPreparationDraft>(facility).Choices;
                int mounds = EM.GetBuffer<LandfillGradingMound>(facility, true).Length;
                if (EM.HasBuffer<LandfillGradingSubsection>(facility))
                    foreach (var section in EM.GetBuffer<LandfillGradingSubsection>(facility, true))
                        mounds += section.Mounds.Length;
                for (int index = 0; index + 1 < choices.Length && mounds > 0; index += 3)
                {
                    int ratio = LandfillPreparationSystem.DraftRatio(choices[index + 1]);
                    if (choices[index] != 3 || ratio < 2) continue;
                    grading = $",\"inwardRatio\":{ratio},\"mounds\":{mounds}";
                    break;
                }
            }
#endif
            string preparationQuote = FormattableString.Invariant(
                $"\"revision\":{project.Revision},\"design\":{(int)project.Design},\"creditedArea\":{credited:R},\"orderArea\":{quote.OutstandingArea:R},\"reworkEstimate\":{project.AcceptedReworkEstimate:R}{grading}");
            string topsoil = preparation.ReadGradingTopsoil(facility);
            if (topsoil.Length > 0) preparationQuote += ",\"gradingTopsoil\":" + topsoil;
            if (EM.Exists(project.Area) && EM.HasBuffer<LandfillCornerFenceHold>(project.Area))
            {
                string exterior = preparation.ReadCornerFinish(facility, preparation.ReadGradingDraft(facility));
                if (exterior.Length > 2)
                    preparationQuote += (preparation.MixedShoulderEdge(facility) >= 0 || preparation.HasIndependentShoulders(facility)
                        ? ",\"gradedShoulders\":" : ",\"gradedCorners\":") + exterior;
            }
            estimate = "{" + area + ",\"preparation\":{" + preparationQuote + "}}";
            return true;
        }

        private bool StartingCappingCover => m_CappingStep == CappingStep.Starting && m_Request == m_CappingFacility;
        private bool SwappingCappingCover => m_CappingStep == CappingStep.Swapping && m_TimedFacility == m_CappingFacility;
        internal bool CanUseStandaloneCoverControls(Entity facility) =>
            m_CappingStep == CappingStep.None && !HasCappingPlan(facility);

        internal bool HasCappingPlan(Entity facility) =>
            Exists(facility) && EM.HasComponent<LandfillCappingPlan>(facility);

        internal bool CappingSlotAvailable =>
            InGame && !MaintenanceLocksWork && m_CappingStep == CappingStep.None && !Busy && !HasTimedStage &&
            m_CappingTerrainReview == null;

        private bool HasAbortWindow => m_CappingStaged &&
            (m_CappingStep == CappingStep.Swapping || m_CappingStep == CappingStep.BeforeClosure);

        private bool IsCancellingCapping => m_CappingCancellation != CappingCancellation.None;

        internal bool CanResetCapping(Entity facility) => HasCappingPlan(facility) &&
            !m_Closure.IsConversionRunning(facility) &&
            m_Step == Step.Idle && (m_Command == 0 ||
                (m_Command == 4 && StartingCappingCover && facility == m_CappingFacility));

        internal bool IsPreCapping(Entity facility) => facility == m_CappingFacility &&
            m_CappingStep == CappingStep.BeforeCover &&
            !m_CapApplicationStarted;

        internal bool CanPauseCapping(Entity facility) => facility == m_CappingFacility &&
            (SwappingCappingCover ? CanPauseSwap :
                (m_CappingStep == CappingStep.BeforeCover || m_CappingStep == CappingStep.BeforeClosure) && !Busy);

        internal bool CappingPaused(Entity facility) => facility == m_CappingFacility &&
            (SwappingCappingCover ? SwapPaused : m_CappingClock.Paused);

        internal void ToggleCappingPause(Entity facility)
        {
            if (!InGame || !CanPauseCapping(facility)) return;
            if (SwappingCappingCover)
            {
                ToggleSwapPause();
                return;
            }
            uint frame = m_Simulation.frameIndex;
            if (m_CappingStep == CappingStep.BeforeCover) ToggleDeliveryPause(frame, m_CappingClock);
            m_CappingClock.TogglePause(frame);
            ToggleCappingAbortPause(frame);
            Mod.log.Info($"CAPPING HOLD facility={facility} paused={m_CappingClock.Paused} frame={frame}");
        }

        internal string CappingGauges(Entity facility)
        {
            if (facility != m_CappingFacility || m_CappingStep == CappingStep.None) return "";
            uint total = CappingDelay, left = m_CappingClock.RemainingTicks;
            int completed = 0;
            string timer = FirstCoverLabel;
            if (SwappingCappingCover)
            {
                completed = m_CappingCoverIndex + 1;
                total = StageDuration(completed);
                left = m_StageClock.RemainingTicks;
                timer = NextCoverLabel;
            }
            else if (m_CappingStep == CappingStep.BeforeClosure)
            {
                completed = m_CappingStaged ? CoverLabels.Length : 1;
                total = ClosureDuration;
                timer = "Closure";
            }
            int delivered = m_CappingStep == CappingStep.BeforeClosure ? 100 : CurrentCapDeliveryPercent;
            int minimum = NeedsCapDeliveries && m_CappingStep != CappingStep.BeforeClosure ? MinimumCapDeliveryPercent : 0;
            bool waiting = minimum > 0 && !m_CapApplicationStarted;
            uint ordering = minimum > 0 ? CapOrderingLeft : 0;
            bool materialsOrdered = NeedsCapDeliveries;
            return $"[{completed},{delivered},{total},{left},\"{timer}\",{(m_CappingStaged ? 1 : 0)},{minimum},{(waiting ? 1 : 0)},{ordering},{CapOrderDuration},{(materialsOrdered ? 1 : 0)},{(LegacyCap ? 1 : 0)}]";
        }

        private bool NeedsCapDeliveries => LandfillWorkPolicy.MaterialPercent(m_CappingInputs) > 0;
        // Use the saved schedule so a reload preserves the delivery and closure clocks.
        private bool FastCap => m_CappingSeconds != null && m_CappingSeconds.Length > 0 && m_CappingSeconds[0] == 2;
        private uint ClosureDuration => FastCap ? 2 * CoverStageClock.TicksPerSecond : CappingDelayTicks * m_CappingTimeScale;
        private uint CapOrderDuration => FastCap ? 2 * CoverStageClock.TicksPerSecond : CapOrderTicks * m_CappingTimeScale;
        private uint CapDeliveryTail => FastCap ? CoverStageClock.TicksPerSecond : (CapOrderTicks - CapFirstDeliveryTicks) * m_CappingTimeScale;
        private uint CapOrderingLeft => m_CapDeliveryClock.RemainingTicks - Math.Min(m_CapDeliveryClock.RemainingTicks, CapDeliveryTail);
        private bool CapIsOrdering => NeedsCapDeliveries && CapOrderingLeft > 0;
        private int CurrentCapDeliveryPercent => NeedsCapDeliveries
            ? CapDeliveryPercent(m_CapDeliveryClock.RemainingTicks, CapDeliveryTail) : 100;

        internal static int CapDeliveryPercent(uint remaining, uint tail)
        {
            if (remaining == 0) return 100;
            if (remaining >= 2 * tail) return 0;
            if (remaining == tail) return MinimumCapDeliveryPercent;
            // Ease in after dispatch, accelerate into the minimum, then ease out.
            double progress = 1d - remaining / (2d * tail);
            return Math.Min(99, (int)(100 * progress * progress * (3 - 2 * progress)));
        }

        private void BeginCapDelivery(uint frame)
        {
            m_CapDeliveryClock.Start(frame, NeedsCapDeliveries ? CapOrderDuration + CapDeliveryTail : 0);
            m_CapApplicationStarted = !NeedsCapDeliveries;
        }

        private void ToggleDeliveryPause(uint frame, CoverStageClock application)
        {
            SampleCapApplication(frame, application);
            m_CapDeliveryClock.TogglePause(frame);
        }

        private void SampleCapApplication(uint frame, CoverStageClock application)
        {
            uint beforeMinimum = NeedsCapDeliveries ? CapOrderingLeft : 0;
            uint elapsed = m_CapDeliveryClock.Sample(frame, advance: m_Simulation.selectedSpeed > 0);
            m_CapApplicationStarted = !NeedsCapDeliveries || CapOrderingLeft == 0;
            // A fast simulation update may cross the threshold by several ticks.
            // Only the part of that update after the minimum counts as application.
            application.Sample(frame, maximumAdvance: elapsed - Math.Min(elapsed, beforeMinimum));
        }

        internal bool CanAbortCapping(Entity facility) =>
            facility == m_CappingFacility && HasCappingPlan(facility) &&
            m_Closure.GetPhase(facility) == LandfillLifecyclePhase.Capping &&
            (!HasAbortWindow || m_CappingAbortClock.RemainingTicks != 0) &&
            (!Busy || (m_Step == Step.Idle && m_Command == 4 && StartingCappingCover));

        internal bool CanRetryCapping(Entity facility)
        {
            if (!InGame || Busy || MaintenanceLocksWork || facility == Entity.Null) return false;
            if (m_CappingTerrainFailures.TryGetValue(facility, out var terrainFailure))
                return HasCappingPlan(facility) && m_Closure.GetPhase(facility) == LandfillLifecyclePhase.Capping &&
                    m_CappingTerrainReview == null && (terrainFailure.Resume ? CappingSlotAvailable : facility == m_CappingFacility);
            return facility == m_CappingFacility &&
                (CanContinueStageStart(facility) ||
                    (SwappingCappingCover && (CanContinueSwap || (!WaitForTools(facility) && SwapWaitingForTool))) || m_ClosureRetryPending);
        }

        internal bool CanRecoverCapping(Entity facility) => InGame && !Busy && !MaintenanceLocksWork &&
            HasCappingPlan(facility) && m_Closure.GetPhase(facility) == LandfillLifecyclePhase.Capping &&
            !m_Closure.IsConversionRunning(facility) && (facility != m_CappingFacility || CanRetryCapping(facility));

        internal void RetryCapping(Entity facility)
        {
            if (!CanRetryCapping(facility)) return;
            if (m_CappingTerrainFailures.TryGetValue(facility, out var terrainFailure))
            {
                if (!BeginCappingTerrainReview(facility, terrainFailure.Resume))
                    BlockCappingTerrainReview(facility, terrainFailure.Resume, "The recorded grading samples are missing");
                return;
            }
            if (m_ClosureRetryPending)
            {
                m_ClosureRetryPending = false;
                m_ClosureWaitDeadline = 0;
            }
            else if (SwappingCappingCover)
            {
                if (CanContinueSwap)
                    ContinueSwap();
                else if (SwapWaitingForTool)
                {
                    if (Mod.CurrentSettings?.ReturnToSelectionToolOnOpen == true)
                        ReturnToSelectionToolIfIdle();
                    m_TimedMessage = SwapWaitingForTool
                        ? $"{EngineersFinalizing} ({PendingToolReason(facility)})."
                        : EngineersFinalizing;
                }
            }
            else ContinueStageStart(facility);
        }

        internal bool CanCloseAreaToolAndRetry(Entity facility) =>
            !WaitForTools(facility) && CanRetryCapping(facility) && m_Tools.activeTool is AreaToolSystem;

        internal void CloseAreaToolAndRetry(Entity facility)
        {
            if (!CanCloseAreaToolAndRetry(facility)) return;
            if (!ReturnToSelectionToolIfIdle())
            {
                SetStatus($"Retry is waiting ({PendingToolReason(facility)}). Finish or cancel the active Area Tool edit, then retry.");
                return;
            }
            RetryCapping(facility);
        }

        internal string RecoverCapping(Entity facility) =>
            CanRecoverCapping(facility) ? CancelCapping(facility, CappingCancellation.Recovery) :
                "Returning to Operating is available after a capping run stops.";

        internal string CappingAbortStatus(Entity facility)
        {
            if (facility != m_CappingFacility || !m_CappingStaged) return "";
            if (!HasAbortWindow)
                return $"The abort countdown starts when {FirstCoverLabel.ToLowerInvariant()} is placed.";
            return m_CappingAbortClock.RemainingTicks == 0 ? "Abort window ended."
                : $"Abort available for {m_CappingAbortClock.RemainingSeconds} simulated s.";
        }

        internal string CappingCoverProgress(Entity facility)
        {
            if (facility != m_CappingFacility) return "";
            return m_CappingStep switch
            {
                CappingStep.BeforeCover or CappingStep.Starting => m_CappingStaged ? "planned" : "single-planned",
                CappingStep.Swapping => CoverLabels[m_CappingCoverIndex],
                CappingStep.BeforeClosure => m_CappingStaged ? CoverLabels[CoverLabels.Length - 1] : "single",
                _ => ""
            };
        }

        private void SampleCappingAbortWindow(uint frame)
        {
            if (!HasAbortWindow || m_CappingAbortClock.RemainingTicks == 0) return;
            m_CappingAbortClock.Sample(frame);
            if (m_CappingAbortClock.RemainingTicks == 0)
                Mod.log.Info($"ABORT WINDOW EXPIRED facility={m_CappingFacility} " +
                    $"frame={frame} speed={m_Simulation.selectedSpeed} limitTicks={AbortWindowTicks}");
        }

        private void ToggleCappingAbortPause(uint frame)
        {
            SampleCappingAbortWindow(frame);
            if (HasAbortWindow && m_CappingAbortClock.RemainingTicks != 0)
                m_CappingAbortClock.TogglePause(frame);
        }

        internal void FinishGradeResetStatus(Entity site,string message)
        {
            if (Status=="Cover removed. The recorded grade is being checked.") Status="";
            SetCappingResult(site,message);
        }

        internal void ClearGradeResetStatus(Entity site)
        {
            if (m_CappingResultFacility == site) m_CappingResult = "";
        }

        private void SetCappingResult(Entity facility, string result)
        {
            m_CappingResultFacility = facility;
            m_CappingResult = result;
            Mod.log.Info($"CAP COVER facility={facility} frame={m_Simulation.frameIndex} " +
                $"speed={m_Simulation.selectedSpeed}: {result}");
        }

        internal string CappingStatus(Entity selected)
        {
            if (selected != Entity.Null && m_CappingTerrainReview?.Site == selected)
                return "Checking approved grading heights before capping continues…";
            if (m_CappingTerrainFailures.TryGetValue(selected, out var terrainFailure)) return terrainFailure.Message;
            if (selected != Entity.Null && selected == m_CappingFacility)
            {
                switch (m_CappingStep)
                {
                    case CappingStep.BeforeCover:
                        if (CapIsOrdering) return $"Ordering materials for {FirstCoverLabel}.";
                        return !m_CapApplicationStarted ? $"Waiting for the {MinimumCapDeliveryPercent}% minimum delivery for {FirstCoverLabel}."
                            : $"Capping · {FirstCoverLabel} in {m_CappingClock.RemainingSeconds} simulated s.";
                    case CappingStep.Starting:
                        return m_TimedMessage;
                    case CappingStep.PropReview:
                        return "Capping paused for the landfill prop decision.";
                    case CappingStep.Swapping:
                        if (CapIsOrdering) return $"Ordering materials for {NextCoverLabel}.";
                        return !m_CapApplicationStarted ? $"Waiting for the {MinimumCapDeliveryPercent}% minimum delivery for {NextCoverLabel}." : TimedStatus;
                    case CappingStep.BeforeClosure:
                        if (m_ClosureRetryPending || double.IsPositiveInfinity(m_ClosureWaitDeadline)) return m_CappingResult;
                        return m_CappingClock.RemainingTicks == 0
                            ? EngineersFinalizing
                            : $"Cover complete · closing in {m_CappingClock.RemainingSeconds} simulated s.";
                }
            }
            if (selected != Entity.Null && selected == m_CappingResultFacility) return m_CappingResult;
            return HasCappingPlan(selected) && m_Closure.GetPhase(selected) == LandfillLifecyclePhase.Capping
                ? "Capping was interrupted. Choose Return to Operating to start again."
                : "";
        }

        internal void StartCapping(Entity facility, bool staged) => StartCoverSequence(facility, staged, clearProps: true);

        internal void StartCappingTest(Entity facility, bool staged) =>
            StartCoverSequence(facility, staged, clearProps: false, developmentTest: true);

        internal string CappingPropDecision(Entity facility)
        {
            if (facility != m_CappingFacility || m_CappingStep != CappingStep.PropReview) return "";
            int seconds = (int)Math.Max(0, Math.Ceiling(m_PropReviewDeadline - UnityEngine.Time.realtimeSinceStartupAsDouble));
            return $"[{seconds},{m_PropReview.MissingCount},{m_PropReview.ModdedCount}]";
        }

        internal void ChooseCappingProps(Entity facility, int choice)
        {
            if (facility != m_CappingFacility || m_CappingStep != CappingStep.PropReview || MaintenanceLocksWork) return;
            if (choice == 3)
            {
                AbortCapping(facility);
                return;
            }
            if (choice != 1 && choice != 2 && (choice != 4 || m_PropReview.MissingCount == 0 || m_PropReview.ModdedCount == 0)) return;
            if (UnityEngine.Time.realtimeSinceStartupAsDouble >= m_PropReviewDeadline)
            {
                CompletePropReview(removePlaceholders: false, removeModdedProps: true, timedOut: true);
                return;
            }
            CompletePropReview(removePlaceholders: choice == 1, removeModdedProps: choice != 2, timedOut: false);
        }

        private void CompletePropReview(bool removePlaceholders, bool removeModdedProps, bool timedOut)
        {
            m_RemoveCappingPlaceholders |= removePlaceholders && m_PropReview.MissingCount > 0;
            m_RemoveCappingModdedProps = removeModdedProps;
            m_PropReviewComplete = true;
            m_CappingStep = CappingStep.BeforeCover;
            SaveCappingProgress();
            if (!timedOut) return;
            string result = m_PropReview.MissingCount > 0
                ? "Prop decision timed out. Missing placeholders will stay."
                : "Prop decision timed out.";
            if (m_PropReview.ModdedCount > 0) result += " Verified modded waste props will be removed.";
            SetCappingResult(m_CappingFacility, result);
            LandfillNotice notice = m_PropReview.MissingCount == 0 ? LandfillNotice.PropReviewTimedOutRemoving :
                m_PropReview.ModdedCount == 0 ? LandfillNotice.PropReviewTimedOutKeeping : LandfillNotice.PropReviewTimedOut;
            World.GetExistingSystemManaged<LandfillLifecycleUISystem>()?.Notify(m_CappingFacility, notice);
        }

        private bool WaitForCappingPropDecision()
        {
            if (!m_ClearCappingProps || m_PropReviewComplete) return false;
            m_RemoveCappingPlaceholders = Mod.CurrentSettings?.RemoveMissingLandfillPlaceholders == true;
            m_PropReview = World.GetExistingSystemManaged<LandfillWastePropSystem>()
                ?.ReviewCappingProps(m_CappingFacility, Source(m_CappingFacility), includeMissing: !m_RemoveCappingPlaceholders);
            if (m_PropReview?.HasCandidates != true) return false;
            m_PropReviewDeadline = UnityEngine.Time.realtimeSinceStartupAsDouble + PropReviewSeconds;
            m_PropReviewWarningSent = false;
            m_CappingStep = CappingStep.PropReview;
            RecordReviewedWastePrefabs();
            SaveCappingProgress();
            SetCappingResult(m_CappingFacility, $"Prop review opened. Missing placeholders: {m_PropReview.MissingCount}. Verified modded props: {m_PropReview.ModdedCount}.");
            World.GetExistingSystemManaged<LandfillLifecycleUISystem>()?.Notify(m_CappingFacility, LandfillNotice.PropReviewOpened);
            return true;
        }

        private void StartCoverSequence(Entity facility, bool staged, bool clearProps, bool acceleratePreview = false,
            bool developmentTest = false)
        {
            if (!CappingSlotAvailable || !FacilityData(facility, out _) || HasCappingPlan(facility))
            {
                SetCappingResult(facility, "Capping is unavailable while another cover operation is active.");
                return;
            }
            try
            {
                var preparation = World.GetExistingSystemManaged<LandfillPreparationSystem>();
                if (developmentTest)
                    Require(preparation.CanStartDevelopmentCover(facility), "Finish or end the active preparation work before starting a cover test");
                else
                    Require(preparation.CanStartCover(facility), "Finish the recorded grading project before starting cover");
                Require(FindTagged(facility) == Entity.Null, "Remove the existing test cover before capping");
                Entity source = Source(facility);
                LifecycleInputLevel inputs = LandfillWorkPolicy.CurrentInputs;
                int fee = 0;
                Entity city = Entity.Null;
                if (inputs == LifecycleInputLevel.Financial)
                {
                    float area = ConversionArea(facility);
                    Require(area > 0, "A readable landfill area is needed to quote the capping fee");
                    fee = LandfillWorkPolicy.Fee(area, staged ? 4 : 2);
                    city = World.GetOrCreateSystemManaged<CitySystem>().City;
                    Require(LandfillWorkPolicy.CanPay(EM, city, fee), $"The city needs {fee:N0} to begin capping");
                }
                Require(FindSurface(Grass, out _), "Grass prefab is unavailable or unsupported");
                var kinds = staged ? ResolveCappingKinds(facility) : null;
                LandfillCappingGradeGrid? gradingGrid = NeedsCappingTerrainReview(facility) ? ReadCappingGradeGrid() : null;

                EM.AddComponentData(facility, new LandfillCappingPlan());
                string result = m_Closure.SetPhase(facility, LandfillLifecyclePhase.Capping, out bool changed);
                if (!changed)
                {
                    EM.RemoveComponent<LandfillCappingPlan>(facility);
                    SetCappingResult(facility, result);
                    return;
                }
                LandfillWorkPolicy.Pay(EM, city, fee);
                if (gradingGrid.HasValue) EM.AddComponentData(facility, gradingGrid.Value);
                m_FirstCoverSource = source;
                ArmCoverSequence(facility, staged, clearProps, inputs, kinds, acceleratePreview);
                preparation.SetCoverQueued(facility, true);
                SaveCappingProgress();
                World.GetExistingSystemManaged<LandfillLifecycleUISystem>()?.Notify(facility, LandfillNotice.PreCappingStarted);
                SetCappingResult(facility, staged ? "Multi-stage capping started." : "Single-stage capping started.");
                ReadMaterials(facility);
            }
            catch (InvalidOperationException ex)
            {
                SetCappingResult(facility, "Capping refused. " + ex.Message + ".");
            }
        }

        private void ArmCoverSequence(Entity facility, bool staged, bool clearProps, LifecycleInputLevel inputs,
            CoverKind[] kinds, bool acceleratePreview)
        {
            m_CappingTimeScale = (uint)LandfillWorkPolicy.CurrentTimeScale;
            m_CappingInputs = inputs;
            m_ResolvedCappingKinds = kinds;
            m_CappingSeconds = CappingSecondsFor(facility, (int)m_CappingTimeScale);
#if LANDFILL_PREPARATION_TRIAL
            if (acceleratePreview) Array.Fill(m_CappingSeconds, 1);
#endif
            m_CappingCoverIndex = 0;
            m_CappingFacility = facility;
            m_CappingStaged = staged;
            m_ClearCappingProps = clearProps;
            m_PropReview = null;
            m_PropReviewComplete = m_RemoveCappingPlaceholders = m_RemoveCappingModdedProps = false;
            m_StageStartApproval = Entity.Null;
            m_CappingStep = CappingStep.BeforeCover;
            m_CappingClock.Start(m_Simulation.frameIndex, CappingDelay);
            BeginCapDelivery(m_Simulation.frameIndex);
            m_PreCappingNoticePending = true;
        }

        private void AdvanceCapping()
        {
            if (m_CappingStep == CappingStep.None) return;
            if (!HasCappingPlan(m_CappingFacility) ||
                m_Closure.GetPhase(m_CappingFacility) != LandfillLifecyclePhase.Capping)
            {
                StopCapping("Capping stopped because the original landfill changed.");
                return;
            }
            if (m_CappingStep == CappingStep.PropReview)
            {
                double left = m_PropReviewDeadline - UnityEngine.Time.realtimeSinceStartupAsDouble;
                if (left <= 0)
                    CompletePropReview(removePlaceholders: false, removeModdedProps: true, timedOut: true);
                else if (left <= PropReviewWarningSeconds && !m_PropReviewWarningSent)
                {
                    m_PropReviewWarningSent = true;
                    World.GetExistingSystemManaged<LandfillLifecycleUISystem>()?.Notify(m_CappingFacility, LandfillNotice.PropReviewClosingSoon);
                }
                return;
            }
            if (m_Simulation.selectedSpeed <= 0) return;
            if (m_PreCappingNoticePending && !IsPreCapping(m_CappingFacility))
            {
                m_PreCappingNoticePending = false;
                World.GetExistingSystemManaged<LandfillLifecycleUISystem>()?.Notify(m_CappingFacility, LandfillNotice.PreCappingComplete);
                if (EntityManager.Exists(m_CappingFacility) && LandfillClosureSystem.PreGradeHolding(EntityManager, m_CappingFacility))
                    EntityManager.RemoveComponent<LandfillPreGrade>(m_CappingFacility);
            }
            if (m_CappingClock.RemainingTicks != 0 || m_CappingClock.Paused) return;
            if (m_CappingStep == CappingStep.BeforeCover)
            {
                if (CurrentCapDeliveryPercent < 100) return;
                if (WaitForCappingPropDecision()) return;
                SetCappingResult(m_CappingFacility, $"Initial countdown complete. Waiting to place {FirstCoverLabel}.");
                m_CappingStep = CappingStep.Starting;
                SaveCappingProgress();
                if (!BeginCappingTerrainReview(m_CappingFacility, resume: false)) QueueCoverStart(m_CappingFacility);
            }
            else if (m_CappingStep == CappingStep.BeforeClosure && !m_ClosureRetryPending)
            {
                if (!CoverToolReady(m_CappingFacility))
                {
                    double now = UnityEngine.Time.realtimeSinceStartupAsDouble;
                    if (m_ClosureWaitDeadline == 0) m_ClosureWaitDeadline = now + ToolAllowance(m_CappingFacility);
                    if (now >= m_ClosureWaitDeadline)
                    {
                        m_ClosureRetryPending = true;
                        ReportClosureCheckFailure($"Engineers paused the closure check ({PendingToolReason(m_CappingFacility)}). Retry the check or return to Operating.");
                    }
                    return;
                }
                Entity cover = EM.GetComponentData<LandfillCappingPlan>(m_CappingFacility).Cover;
                try
                {
                    Require(TryResolveCover(CoverKind.Grass, out Entity grass) && Live(cover) &&
                        IsCover(cover, grass) && !EM.HasComponent<Hidden>(cover) &&
                        FindTagged(m_CappingFacility) == cover, "The verified final grass cover is no longer present");
                    var tag = EM.GetComponentData<LandfillTestCover>(cover);
                    Entity source = Source(m_CappingFacility);
                    Require(tag.Source == source && Matches(cover, Ring(source)), "The final cover boundary changed");
                    if (m_CapDepthRequested)
                    {
                        CaptureCapDepthIfEnabled(m_CappingFacility, m_CappingStaged);
                        Require(EM.HasComponent<LandfillCapDepthState>(m_CappingFacility), "The cap depth baseline is unavailable");
                        SetCapDepth(m_CappingFacility, m_CappingStaged ? CoverLabels.Length : 1);
                    }
                    Entity closed = m_CappingFacility;
                    string result = m_Closure.SetPhase(closed, LandfillLifecyclePhase.Closed, out bool changed);
                    Require(changed, result.TrimEnd('.'));
                    FinishClosedLandfill(closed,source,cover);
                    World.GetExistingSystemManaged<LandfillPlayerOutwardConstruction>()?.ClearResult(closed);
                    World.GetExistingSystemManaged<LandfillLifecycleUISystem>()?.ReportTimedPreparationFailure(closed,"",false);
                    World.GetExistingSystemManaged<LandfillLifecycleUISystem>()?.Notify(closed, LandfillNotice.CappingComplete);
                    StopCapping(result);
                }
                catch (InvalidOperationException ex)
                {
                    m_ClosureRetryPending = true;
                    ReportClosureCheckFailure($"Engineers paused the closure check. {ex.Message.TrimEnd('.')}. Retry the check or return to Operating.");
                }
            }
        }

        private void ReportClosureCheckFailure(string message)
        {
            SetCappingResult(m_CappingFacility, message);
            World.GetExistingSystemManaged<LandfillLifecycleUISystem>()?.Notify(m_CappingFacility, LandfillNotice.EngineeringBlocked, message);
        }

        private void TrackCommittedCappingCover(bool replacing)
        {
            bool firstCover = m_CappingStep == CappingStep.Starting && m_Facility == m_CappingFacility;
            if (!firstCover && !SwappingCappingCover) return;
            EM.SetComponentData(m_CappingFacility, new LandfillCappingPlan { Cover = m_Candidate });
            if (firstCover) World.GetExistingSystemManaged<LandfillPreparationSystem>()?.RecordCoverStarted(m_CappingFacility);
            if (firstCover && m_ClearCappingProps)
                World.GetExistingSystemManaged<LandfillWastePropSystem>()
                    ?.ClearForCommittedCover(m_Facility, m_Source, m_PropReview, m_RemoveCappingPlaceholders, m_RemoveCappingModdedProps);
            if (firstCover)
            {
                m_PropReview = null;
                ClearFirstCoverProgress(EM, m_CappingFacility);
            }
            if (replacing) m_CappingCoverIndex++;
            CoverKind committed = m_CappingStaged ? m_ResolvedCappingKinds[m_CappingCoverIndex] : CoverKind.Grass;
            TraceCoverPiece(m_CappingFacility, m_Candidate, "main");
            UpdateExteriorCoverLayers(m_CappingFacility, EM.GetComponentData<PrefabRef>(m_Candidate).m_Prefab,
                restore: false, refreshDirt: firstCover && committed == CoverKind.Dirt);
            if (firstCover) m_CapDepthRequested = Mod.CurrentSettings?.EnablePhysicalCapDepth == true;
            if (m_CapDepthRequested)
            {
                try
                {
                    CaptureCapDepthIfEnabled(m_CappingFacility, m_CappingStaged);
                    SetCapDepth(m_CappingFacility, m_CappingStaged ? m_CappingCoverIndex + 1 : 1);
                }
                catch (InvalidOperationException error)
                {
                    Mod.log.Warn($"Capping terrain depth deferred for {m_CappingFacility}: {error.Message}");
                }
            }
            RememberCover(m_CappingFacility, (int)committed);
            string label = m_CappingStaged ? CoverLabels[m_CappingCoverIndex] : "Grass";
            if (m_CappingStaged && m_CappingCoverIndex < CoverLabels.Length - 1)
            {
                m_CappingStep = CappingStep.Swapping;
                if (firstCover) m_CappingAbortClock.Start(m_Simulation.frameIndex, FastCap ? 2 * CoverStageClock.TicksPerSecond : AbortWindowTicks * m_CappingTimeScale);
                StartNextCover(m_CappingFacility, m_Candidate, committed, StageDuration(m_CappingCoverIndex + 1));
                SaveCappingProgress();
                SetCappingResult(m_CappingFacility, $"{label} committed. {NextCoverLabel} countdown started.");
                return;
            }
            if (HasTimedStage) CompleteTimedStage($"{label} committed.");
            m_CappingStep = CappingStep.BeforeClosure;
            m_ClosureRetryPending = false;
            m_ClosureWaitDeadline = 0;
            uint closureDelay = ClosureDuration;
#if LANDFILL_PREPARATION_TRIAL
            if (m_CappingSeconds[m_CappingSeconds.Length - 1] == 1)
                closureDelay = CoverStageClock.TicksPerSecond;
#endif
            m_CappingClock.Start(m_Simulation.frameIndex, closureDelay);
            SaveCappingProgress();
            SetCappingResult(m_CappingFacility, $"{label} committed. Closure countdown started.");
        }

        private void StopCapping(string result)
        {
            SetCappingResult(m_CappingFacility, result);
            if (EM.HasComponent<LandfillCappingProgress>(m_CappingFacility))
                EM.RemoveComponent<LandfillCappingProgress>(m_CappingFacility);
            ClearFirstCoverProgress(EM, m_CappingFacility);
            World.GetExistingSystemManaged<LandfillPreparationSystem>()?.SetCoverQueued(m_CappingFacility, false);
            m_CappingFacility = Entity.Null;
            m_CappingStep = CappingStep.None;
            m_PropReview = null;
            m_PreCappingNoticePending = false;
            m_ClosureRetryPending = false;
            m_ClosureWaitDeadline = 0;
        }

        internal string AbortCapping(Entity facility)
        {
            if (facility == m_CappingFacility) SampleCappingAbortWindow(m_Simulation.frameIndex);
            if (!CanAbortCapping(facility))
                return "Abort is unavailable. Check the lifecycle state and abort timer.";
            return CancelCapping(facility, CappingCancellation.Abort);
        }

        internal string CouncilCoverBlocker(Entity site, bool preview)
        {
            if (!HasCappingPlan(site)) return "The original capping record is missing.";
            if (EM.HasComponent<LandfillConversionSoilApplied>(site)) return "Conversion soil has already been placed over this cap.";
            if (m_Closure.IsConversionRunning(site)) return "Finish the conversion first.";
            if (m_Step!=Step.Idle) return $"The surface tool is busy ({m_Step}). Finish or cancel that edit.";
            if (!CanResetCapping(site)) return "A cover command is pending. Wait for it to finish.";
            if (m_Tools.activeTool is not DefaultToolSystem && m_Tools.activeTool!=m_Tool)
                return $"Close the active editing tool first ({PendingToolReason()}).";
            if (preview) return "";
            try
            {
                var actual=FindTagged(site);
                var expected=EM.GetComponentData<LandfillCappingPlan>(site).Cover;
                if(actual!=Entity.Null && actual!=expected) return "The marked cover does not match this landfill's recorded cap.";
                if(actual==Entity.Null && Live(expected)) return "The recorded cap has lost its ownership marker.";
            }
            catch(InvalidOperationException error) { return "Unable to verify the cap. "+error.Message; }
            return "";
        }

        internal string ResetCapping(Entity facility, bool forRegrade = false)
        {
            if (forRegrade ? Mod.CurrentSettings?.AllowLandfillRegrading != true : Mod.CurrentSettings?.EnableDevelopmentStateReset != true)
                return forRegrade ? "Enable Allow regrading in Options." : "Enable development state reset in Options to use Reset capping.";
            if (facility == m_CappingFacility && facility == m_Facility && HasCappingPlan(facility) &&
                !m_Closure.IsConversionRunning(facility) &&
                (m_Step == Step.Activate || m_Step == Step.Preview || m_Step == Step.Commit || m_Step == Step.Clear))
            {
                m_QueuedCappingReset = facility;
                m_CancelAfterPlacement = Entity.Null;
                const string queued = "Reset queued. The current cover is being checked before reset.";
                SetCappingResult(facility, queued);
                return queued;
            }
            if (m_Tools.activeTool is not DefaultToolSystem &&
                m_Tools.activeTool != m_Tool &&
                (Mod.CurrentSettings.ReturnToSelectionToolOnOpen != true || !ReturnToSelectionToolIfIdle()))
                return $"Reset is waiting ({PendingToolReason()}). Close the editing tool, or enable Return to selection tool when Management opens to close an idle tool.";
            if (!CanResetCapping(facility))
                return "Reset is waiting for the current tool transaction or conversion to finish.";
            return CancelCapping(facility, forRegrade ? CappingCancellation.Regrade : CappingCancellation.Reset);
        }

        private string CancelCapping(Entity facility, CappingCancellation action)
        {
            try
            {
                Require(!EM.HasComponent<LandfillConversionSoilApplied>(facility), "Conversion soil is already installed above this cap");
                Entity cover = FindTagged(facility);
                Entity expected = EM.GetComponentData<LandfillCappingPlan>(facility).Cover;
                Require(cover == Entity.Null || cover == expected, "A cover could not be verified as part of this capping plan");
                Require(cover != Entity.Null || !Live(expected), "The associated cover no longer carries its verified marker");
                if (action == CappingCancellation.Recovery && cover == Entity.Null)
                    CheckMissingCoverForRemoval(facility);
                if (facility == m_CappingFacility)
                {
                    m_Command = 0;
                    m_StageStartApproval = Entity.Null;
                    StopCapping($"Capping countdown cancelled for {action.ToString().ToLowerInvariant()}.");
                }
                if (facility == m_TimedFacility) CompleteTimedStage("Staged cover cancelled.");
                m_CappingCancellation = action;
                if (cover == Entity.Null)
                {
                    FinishCappingCancellation(facility);
                    return "";
                }
                m_Request = facility;
                m_Command = 2;
                m_AbortRemovalDeadline = UnityEngine.Time.realtimeSinceStartupAsDouble + StageStartWaitSeconds;
                SetCappingResult(facility, $"{action} requested. Waiting to verify and remove the cover.");
                return "";
            }
            catch (InvalidOperationException ex)
            {
                return $"{action} refused. {ex.Message}.";
            }
        }

        private string FinishCappingCancellation(Entity facility)
        {
            CappingCancellation action = m_CappingCancellation;
            m_CappingCancellation = CappingCancellation.None;
            try { RemoveCapDepth(facility); }
            catch (InvalidOperationException error)
            {
                string blocked = $"{action} paused. {error.Message.TrimEnd('.')}. Restore the recorded terrain before retrying.";
                SetCappingResult(facility, blocked);
                return blocked;
            }
            bool finished = m_Closure.TryResetCoverPhase(facility, allowClosed: action == CappingCancellation.Reset || action == CappingCancellation.Regrade, forRegrade: action == CappingCancellation.Regrade);
            if (finished)
            {
                m_CappingTerrainFailures.Remove(facility);
                try { SetClosureRail(Source(facility),Entity.Null); UnjoinGrass(facility); }
                catch(Exception e){ Mod.log.Warn("Restore closed perimeter: "+e.Message); }
                UpdateExteriorCoverLayers(facility, Entity.Null, restore: true);
                World.GetExistingSystemManaged<LandfillPreparationSystem>()?.RecordCoverCancelled(facility, action == CappingCancellation.Abort);
                World.GetExistingSystemManaged<LandfillPlayerOutwardConstruction>()?.ClearResult(facility);
            }
            string result = !finished ? $"{action} is unavailable." : action switch
            {
                CappingCancellation.Regrade => "Cover removed. The recorded grade is being checked.",
                CappingCancellation.Abort => "Capping aborted. Landfill returned to Operating.",
                CappingCancellation.Recovery => "Landfill returned to Operating. You can begin pre-capping again.",
                _ => "Capping reset. Landfill returned to Operating."
            };
            SetCappingResult(facility, result);
            return result;
        }

        private void ResetCappingRuntime()
        {
            m_CappingFacility = m_CappingResultFacility = Entity.Null;
            m_CappingTerrainReview = null;
            m_CappingTerrainFailures.Clear();
            m_CappingStep = CappingStep.None;
            m_PreCappingNoticePending = false;
            m_ClosureRetryPending = false;
            m_ClosureWaitDeadline = 0;
            m_CappingCancellation = CappingCancellation.None;
            m_CapDepthRequested = false;
            m_CappingResult = "";
            m_CappingMaterialsEstimate = "";
            m_PropReview = null;
        }
    }
}
