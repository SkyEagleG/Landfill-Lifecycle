using System;
using Colossal.Serialization.Entities;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;

namespace LANDFILLLIFECYCLE
{
    // CoverIndex is -1 until native Apply verifies the first cover. A tool preview
    // is never a committed cover and is rebuilt after loading.
    public struct LandfillCappingProgress : IComponentData, ISerializable
    {
        internal FixedList32Bytes<int> StageSeconds;
        internal int CoverIndex, SwapAttempts;
        internal uint TimeScale, ApplicationTicks, DeliveryTicks, AbortTicks, RetryTicks;
        internal LifecycleInputLevel Inputs;
        internal bool Staged, Paused, CapDepth, RetryWindow, NeedsRetry;

        public void Serialize<T>(T writer) where T : IWriter
        {
            writer.Write(CoverIndex);
            writer.Write(SwapAttempts);
            writer.Write(TimeScale);
            writer.Write(ApplicationTicks);
            writer.Write(DeliveryTicks);
            writer.Write(AbortTicks);
            writer.Write(RetryTicks);
            writer.Write((int)Inputs);
            writer.Write(Staged);
            writer.Write(Paused);
            writer.Write(CapDepth);
            writer.Write(RetryWindow);
            writer.Write(NeedsRetry);
            foreach (int seconds in StageSeconds) writer.Write(seconds);
        }

        public void Deserialize<T>(T reader) where T : IReader
        {
            reader.Read(out CoverIndex);
            reader.Read(out SwapAttempts);
            reader.Read(out TimeScale);
            reader.Read(out ApplicationTicks);
            reader.Read(out DeliveryTicks);
            reader.Read(out AbortTicks);
            reader.Read(out RetryTicks);
            reader.Read(out int inputs);
            Inputs = (LifecycleInputLevel)inputs;
            reader.Read(out Staged);
            reader.Read(out Paused);
            reader.Read(out CapDepth);
            reader.Read(out RetryWindow);
            reader.Read(out NeedsRetry);
            StageSeconds.Clear();
            for (int i = 0; i < 6; i++)
            {
                reader.Read(out int seconds);
                StageSeconds.Add(seconds);
            }
        }
    }

    public struct LandfillFirstCoverProgress : IComponentData, ISerializable
    {
        internal Entity Source;
        internal int Step, MissingCount, ModdedCount;
        internal float ReviewSeconds;
        internal bool ClearProps, Reviewed, RemovePlaceholders, RemoveModdedProps, Warned, PreparationNotice;

        public void Serialize<T>(T writer) where T : IWriter
        {
            writer.Write(Source);
            writer.Write(Step);
            writer.Write(MissingCount);
            writer.Write(ModdedCount);
            writer.Write(ReviewSeconds);
            writer.Write(ClearProps);
            writer.Write(Reviewed);
            writer.Write(RemovePlaceholders);
            writer.Write(RemoveModdedProps);
            writer.Write(Warned);
            writer.Write(PreparationNotice);
        }

        public void Deserialize<T>(T reader) where T : IReader
        {
            reader.Read(out Source);
            reader.Read(out Step);
            reader.Read(out MissingCount);
            reader.Read(out ModdedCount);
            reader.Read(out ReviewSeconds);
            reader.Read(out ClearProps);
            reader.Read(out Reviewed);
            reader.Read(out RemovePlaceholders);
            reader.Read(out RemoveModdedProps);
            reader.Read(out Warned);
            reader.Read(out PreparationNotice);
        }
    }

    [InternalBufferCapacity(4)]
    public struct LandfillReviewedWastePrefab : IBufferElementData, ISerializable
    {
        internal Entity Prefab;

        public void Serialize<T>(T writer) where T : IWriter => writer.Write(Prefab);
        public void Deserialize<T>(T reader) where T : IReader => reader.Read(out Prefab);
    }

    public partial class LandfillSurfacePrototype
    {
        private EntityQuery m_SavedCappingProgress;
        private bool m_RestoreLoadedCapping;
        private Entity m_FirstCoverSource;

        private void SaveCappingProgress()
        {
            bool swapping = SwappingCappingCover;
            bool first = m_CappingStep is CappingStep.BeforeCover or CappingStep.PropReview or CappingStep.Starting;
            if ((!first && !swapping && m_CappingStep != CappingStep.BeforeClosure) || !HasCappingPlan(m_CappingFacility)) return;
            if (first) SaveFirstCoverProgress();

            var clock = swapping ? m_StageClock : m_CappingClock;
            var progress = new LandfillCappingProgress
            {
                CoverIndex = first ? -1 : m_CappingCoverIndex,
                SwapAttempts = swapping ? m_SwapAttempts : 0,
                TimeScale = m_CappingTimeScale,
                Inputs = m_CappingInputs,
                ApplicationTicks = clock.RemainingTicks,
                DeliveryTicks = first || swapping ? m_CapDeliveryClock.RemainingTicks : 0,
                AbortTicks = m_CappingAbortClock.RemainingTicks,
                RetryTicks = swapping && m_RetryWindowActive ? m_RetryClock.RemainingTicks : 0,
                Staged = m_CappingStaged,
                Paused = clock.Paused,
                CapDepth = m_CapDepthRequested,
                RetryWindow = swapping && m_RetryWindowActive,
                NeedsRetry = first ? m_StageStartApproval == m_CappingFacility : swapping ? m_AwaitingRetryApproval : m_ClosureRetryPending
            };
            foreach (int seconds in m_CappingSeconds) progress.StageSeconds.Add(seconds);
            if (EM.HasComponent<LandfillCappingProgress>(m_CappingFacility))
                EM.SetComponentData(m_CappingFacility, progress);
            else EM.AddComponentData(m_CappingFacility, progress);
        }

        private void SaveFirstCoverProgress()
        {
            var progress = new LandfillFirstCoverProgress
            {
                Source = m_FirstCoverSource,
                Step = (int)m_CappingStep,
                MissingCount = m_PropReview?.MissingCount ?? 0,
                ModdedCount = m_PropReview?.ModdedCount ?? 0,
                ReviewSeconds = m_CappingStep == CappingStep.PropReview
                    ? (float)Math.Clamp(m_PropReviewDeadline - UnityEngine.Time.realtimeSinceStartupAsDouble, 0, PropReviewSeconds) : 0,
                ClearProps = m_ClearCappingProps,
                Reviewed = m_PropReviewComplete,
                RemovePlaceholders = m_RemoveCappingPlaceholders,
                RemoveModdedProps = m_RemoveCappingModdedProps,
                Warned = m_PropReviewWarningSent,
                PreparationNotice = m_PreCappingNoticePending
            };
            if (EM.HasComponent<LandfillFirstCoverProgress>(m_CappingFacility))
                EM.SetComponentData(m_CappingFacility, progress);
            else EM.AddComponentData(m_CappingFacility, progress);
        }

        private void RecordReviewedWastePrefabs()
        {
            if (EM.HasBuffer<LandfillReviewedWastePrefab>(m_CappingFacility))
                EM.RemoveComponent<LandfillReviewedWastePrefab>(m_CappingFacility);
            if (m_PropReview?.ModdedPrefabs.Count is not > 0) return;
            var prefabs = EM.AddBuffer<LandfillReviewedWastePrefab>(m_CappingFacility);
            foreach (Entity prefab in m_PropReview.ModdedPrefabs)
                prefabs.Add(new LandfillReviewedWastePrefab { Prefab = prefab });
        }

        internal static void ClearFirstCoverProgress(EntityManager manager, Entity facility)
        {
            if (manager.HasComponent<LandfillFirstCoverProgress>(facility))
                manager.RemoveComponent<LandfillFirstCoverProgress>(facility);
            if (manager.HasBuffer<LandfillReviewedWastePrefab>(facility))
                manager.RemoveComponent<LandfillReviewedWastePrefab>(facility);
            if (manager.HasComponent<LandfillCappingGradeGrid>(facility))
                manager.RemoveComponent<LandfillCappingGradeGrid>(facility);
        }

        private void RestoreCappingAfterLoad()
        {
            if (m_CappingTerrainReview != null)
            {
                UpdateCappingTerrainReview();
                return;
            }
            if (!m_RestoreLoadedCapping || m_RefreshLoadedGradedCovers || !CappingSlotAvailable) return;
            m_RestoreLoadedCapping = false;
            using var facilities = m_SavedCappingProgress.ToEntityArray(Allocator.Temp);
            foreach (Entity facility in facilities)
            {
                if (m_Closure.GetPhase(facility) != LandfillLifecyclePhase.Capping) continue;
                if (TryRestoreCapping(facility)) return;
            }
        }

        internal bool CanRetrySavedCover(Entity site) =>
            !m_RestoreLoadedCapping && !m_RefreshLoadedGradedCovers && CappingSlotAvailable &&
            m_CappingTerrainReview == null && EM.HasComponent<LandfillCappingProgress>(site) &&
            CanRecoverCapping(site) && !m_CappingTerrainFailures.ContainsKey(site);

        internal string RetrySavedCover(Entity site) =>
            CanRetrySavedCover(site) && TryRestoreCapping(site) ? "Resuming the recorded cover stage." : CappingStatus(site);

        private bool TryRestoreCapping(Entity facility)
        {
            try
            {
                if (EM.GetComponentData<LandfillCappingProgress>(facility).CoverIndex == -1 && BeginCappingTerrainReview(facility))
                    return true;
                RestoreCapping(facility);
                return true;
            }
            catch (InvalidOperationException error)
            {
                SetCappingResult(facility, $"Capping could not resume. {error.Message.TrimEnd('.')}. Choose Return to Operating to start again.");
                return false;
            }
        }

        private void RestoreBeforeFirstCover(Entity facility, Entity cover, LandfillCappingProgress saved, CoverKind[] kinds)
        {
            Require(cover == Entity.Null && FindTagged(facility) == Entity.Null, "A cover already exists at the saved landfill");
            Require(EM.HasComponent<LandfillFirstCoverProgress>(facility), "The first-cover checkpoint is missing");
            var first = EM.GetComponentData<LandfillFirstCoverProgress>(facility);
            var step = (CappingStep)first.Step;
            Require(step is CappingStep.BeforeCover or CappingStep.PropReview or CappingStep.Starting,
                "The first-cover checkpoint is invalid");
            Require(first.Source != Entity.Null && Source(facility) == first.Source, "The original landfill area changed");
            Require(step != CappingStep.PropReview ||
                (first.MissingCount > 0 || first.ModdedCount > 0) && float.IsFinite(first.ReviewSeconds),
                "The prop review checkpoint is invalid");

            uint frame = m_Simulation.frameIndex;
            m_FirstCoverSource = first.Source;
            m_CappingFacility = facility;
            m_CappingStep = step;
            m_CappingStaged = saved.Staged;
            m_CappingCoverIndex = 0;
            m_CappingTimeScale = saved.TimeScale;
            m_CappingInputs = saved.Inputs;
            m_CappingSeconds = saved.StageSeconds.ToArray();
            m_ResolvedCappingKinds = kinds;
            m_CapDepthRequested = false;
            m_CappingClock.Start(frame, saved.ApplicationTicks, saved.Paused);
            m_CapDeliveryClock.Start(frame, saved.DeliveryTicks, saved.Paused);
            m_CappingAbortClock.Start(frame, 0);
            m_CapApplicationStarted = !NeedsCapDeliveries || CapOrderingLeft == 0;
            m_PreCappingNoticePending = first.PreparationNotice;
            m_ClearCappingProps = first.ClearProps;
            m_PropReviewComplete = first.Reviewed;
            m_RemoveCappingPlaceholders = first.RemovePlaceholders;
            m_RemoveCappingModdedProps = first.RemoveModdedProps;
            m_PropReviewWarningSent = first.Warned;
            m_PropReviewDeadline = UnityEngine.Time.realtimeSinceStartupAsDouble + Math.Clamp(first.ReviewSeconds, 0, PropReviewSeconds);
            m_PropReview = null;
            if (first.MissingCount > 0 || first.ModdedCount > 0)
            {
                m_PropReview = new LandfillPropReview { MissingCount = first.MissingCount, ModdedCount = first.ModdedCount };
                if (EM.HasBuffer<LandfillReviewedWastePrefab>(facility))
                    foreach (var entry in EM.GetBuffer<LandfillReviewedWastePrefab>(facility, true))
                        if (entry.Prefab != Entity.Null) m_PropReview.ModdedPrefabs.Add(entry.Prefab);
            }
            m_StageStartApproval = Entity.Null;
            if (step == CappingStep.Starting)
            {
                if (saved.NeedsRetry) m_StageStartApproval = facility;
                else QueueCoverStart(facility);
            }
            ReadMaterials(facility);
            SetCappingResult(facility, saved.NeedsRetry
                ? $"Engineers paused work before {FirstCoverLabel}. Retry this stage or return to Operating."
                : $"Capping restored before {FirstCoverLabel}.");
            Mod.log.Info($"CAPPING_RESUME facility={facility} stage=0 state={step} applicationTicks={saved.ApplicationTicks} " +
                $"deliveryTicks={saved.DeliveryTicks} reviewSeconds={first.ReviewSeconds:F1} paused={saved.Paused} retry={saved.NeedsRetry}");
        }

        private void RestoreCapping(Entity facility)
        {
            var saved = EM.GetComponentData<LandfillCappingProgress>(facility);
            Entity cover = EM.GetComponentData<LandfillCappingPlan>(facility).Cover;
            Require(saved.CoverIndex >= -1 && saved.CoverIndex < (saved.Staged ? CoverLabels.Length : 1) &&
                saved.TimeScale is 1 or 3 or 10 && Enum.IsDefined(typeof(LifecycleInputLevel), saved.Inputs) &&
                saved.StageSeconds.Length == CoverLabels.Length + 1, "The saved capping stage is invalid");
            foreach (int seconds in saved.StageSeconds)
                Require(seconds > 0 && seconds <= 600, "The saved capping schedule is invalid");

            // The old drainage countdown was shorter than the seal countdown.
            // Fast schedules have equal timers, so check the installed intermediate cover.
            bool legacy = saved.Staged && saved.StageSeconds[1] < saved.StageSeconds[2];
            if (saved.Staged && saved.StageSeconds[1] == saved.StageSeconds[2] && Live(cover))
            {
                legacy = saved.CoverIndex == 1 && (Matches(CoverKind.Gravel) || Matches(CoverKind.LightStone)) ||
                    saved.CoverIndex == 2 && Matches(CoverKind.Resin);
            }
            bool Matches(CoverKind kind) => TryResolveCover(kind, out var found) && IsCover(cover, found);
            var kinds = saved.Staged ? ResolveCappingKinds(facility, legacy) : null;
            if (saved.CoverIndex == -1)
            {
                RestoreBeforeFirstCover(facility, cover, saved, kinds);
                return;
            }
            Require(Live(cover) && EM.HasComponent<LandfillTestCover>(cover) && !EM.HasComponent<Hidden>(cover),
                "The last committed cover is unavailable");
            Require(ReadOwnedCover(cover).Facility == facility, "The committed cover belongs to another landfill");
            // A vanilla stage may still be installed after enabling the custom pack.
            if (saved.Staged && !legacy)
            {
                // An older multipart save can still have its original custom stage.
                if (saved.CoverIndex == 0 && Matches(CoverKind.Clay)) kinds[0] = CoverKind.Clay;
                if (saved.CoverIndex == 1 && Matches(CoverKind.Liner)) kinds[1] = CoverKind.Liner;
                if (saved.CoverIndex == 0 && Matches(CoverKind.Dirt)) kinds[0] = CoverKind.Dirt;
                if (saved.CoverIndex == 1 && Matches(CoverKind.Pavement)) kinds[1] = CoverKind.Pavement;
                if (saved.CoverIndex == 2 && Matches(CoverKind.Sand)) kinds[2] = CoverKind.Sand;
            }
            CoverKind current = saved.Staged ? kinds[saved.CoverIndex] : CoverKind.Grass;
            Require(TryResolveCover(current, out Entity prefab) && IsCover(cover, prefab),
                "The installed cover does not match the saved capping stage");

            uint frame = m_Simulation.frameIndex;
            m_CappingFacility = facility;
            m_CappingStaged = saved.Staged;
            m_CappingCoverIndex = saved.CoverIndex;
            m_CappingTimeScale = saved.TimeScale;
            m_CappingInputs = saved.Inputs;
            m_CappingSeconds = saved.StageSeconds.ToArray();
            m_ResolvedCappingKinds = kinds;
            m_CapDepthRequested = saved.CapDepth;
            m_CappingAbortClock.Start(frame, saved.AbortTicks, saved.Paused);

            if (saved.Staged && saved.CoverIndex < CoverLabels.Length - 1)
            {
                m_CappingStep = CappingStep.Swapping;
                m_CappingClock.Start(frame, 0);
                m_TimedFacility = facility;
                m_TimedCover = cover;
                m_TimedCoverKind = current;
                m_LastSwapCheck = frame;
                m_SwapAttempts = saved.SwapAttempts;
                m_StageClock.Start(frame, saved.ApplicationTicks, saved.Paused);
                m_CapDeliveryClock.Start(frame, saved.DeliveryTicks, saved.Paused);
                m_CapApplicationStarted = !NeedsCapDeliveries || CapOrderingLeft == 0;
                m_RetryWindowActive = saved.RetryWindow;
                m_RetryClock.Start(frame, saved.RetryTicks, saved.Paused);
                m_AwaitingRetryApproval = saved.NeedsRetry;
                m_TimedMessage = saved.NeedsRetry
                    ? $"Engineers paused work on {NextCoverLabel}. Retry this stage or return to Operating."
                    : $"Waiting to place {NextCoverLabel}.";
            }
            else
            {
                m_CappingStep = CappingStep.BeforeClosure;
                m_CappingClock.Start(frame, saved.ApplicationTicks, saved.Paused);
                m_ClosureRetryPending = saved.NeedsRetry;
            }
            ReadMaterials(facility);
            SetCappingResult(facility, m_ClosureRetryPending
                ? "Engineers paused the closure check. Retry the check or return to Operating."
                : "Capping restored from the last committed cover.");
            Mod.log.Info($"CAPPING_RESUME facility={facility} stage={saved.CoverIndex + 1} cover={cover} " +
                $"applicationTicks={saved.ApplicationTicks} deliveryTicks={saved.DeliveryTicks} " +
                $"abortTicks={saved.AbortTicks} paused={saved.Paused} retry={saved.NeedsRetry}");
        }
    }
}
