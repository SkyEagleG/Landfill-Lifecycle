#if LANDFILL_PREPARATION_TRIAL
using System;
using Game.Areas;
using Game.Common;
using Game.Rendering;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;

namespace LANDFILLLIFECYCLE
{
    public sealed partial class LandfillPreparationTrial
    {
        private bool m_PreGradeSmoke, m_PreGradeStarted;
        private uint m_PreGradeTrialFrame;

        private void BeginPreGradeSmoke(NativeArray<Entity> areas)
        {
            var closure = World.GetExistingSystemManaged<LandfillClosureSystem>();
            foreach (Entity area in areas)
            {
                Entity site = EntityManager.GetComponentData<Owner>(area).m_Owner;
                if (!closure.IsLandfill(site) || closure.GetPhase(site) != LandfillLifecyclePhase.Operating ||
                    !closure.TryReadStorage(site, out _, out _)) continue;
                if (m_Facility == Entity.Null || site.Index < m_Facility.Index) m_Facility = site;
            }
            if (m_Facility == Entity.Null)
            {
                if (m_Step != Step.PreGradeWaitingForLandfill)
                {
                    m_Deadline = DateTime.UtcNow.AddMinutes(8);
                    m_Step = Step.PreGradeWaitingForLandfill;
                    Log($"PRE_GRADE_SMOKE_AWAITING_LANDFILL managedMeshUpdates={World.GetExistingSystemManaged<ManagedBatchSystem>()?.Enabled}");
                }
                return;
            }
            m_PreGradeStarted = false;
            World.GetExistingSystemManaged<ToolSystem>().selected = m_Facility;
            ShowPreparation();
            m_Deadline = DateTime.UtcNow.AddSeconds(90);
            m_Step = Step.PreGradeReview;
            Log($"PRE_GRADE_SMOKE_SELECTED site={m_Facility} managedMeshUpdates={World.GetExistingSystemManaged<ManagedBatchSystem>()?.Enabled}");
        }

        private void VerifyPreGradeSmoke()
        {
            var ui = World.GetExistingSystemManaged<LandfillLifecycleUISystem>();
            Require(DateTime.UtcNow < m_Deadline, "Timed out waiting for verified Pre-grade storage.");
            if (ui.GetSelected() != m_Facility) return;
            var closure = World.GetExistingSystemManaged<LandfillClosureSystem>();
            Require(closure.TryReadStorage(m_Facility, out long waste, out long capacity),
                "Could not read the fixture’s live storage.");
            if (!m_PreGradeStarted)
            {
                string fill = ui.ApplyPreGradeTrialAction(m_Facility, 0);
                Require(LandfillClosureSystem.PreGradeHolding(EntityManager, m_Facility), fill);
                Require(closure.TryReadStorage(m_Facility, out long full, out _) && full == capacity, "Fill did not reach capacity.");
                m_PreGradeStarted = true;
                m_PreGradeTrialFrame = m_Simulation.frameIndex;
                m_Simulation.selectedSpeed = 3f;
                Log($"PRE_GRADE_SMOKE_FILLED before={waste} full={full} capacity={capacity}");
                return;
            }
            if (unchecked(m_Simulation.frameIndex - m_PreGradeTrialFrame) < 720) return;
            Require(waste == capacity && LandfillClosureSystem.PreGradeHolding(EntityManager, m_Facility) &&
                EntityManager.HasComponent<LandfillProcessingExcluded>(m_Facility), "The operating hold did not preserve full storage.");
            m_Simulation.selectedSpeed = 0f;
            ui.ApplyPreGradeTrialAction(m_Facility, 1);
            bool readsRetained = closure.TryReadStorage(m_Facility, out long retained, out _);
            Require(!EntityManager.HasComponent<LandfillPreGrade>(m_Facility) &&
                readsRetained && retained == capacity,
                "Disabling Pre-grade mode did not retain current storage.");
            ui.ApplyPreGradeTrialAction(m_Facility, 0);
            ui.ApplyPreGradeTrialAction(m_Facility, 2);
            Require(EntityManager.HasComponent<LandfillPreGrade>(m_Facility) &&
                EntityManager.GetComponentData<LandfillPreGrade>(m_Facility).EmptyAvailable, "The Empty option did not arm.");
            ui.ApplyPreGradeTrialAction(m_Facility, 3);
            bool readsEmpty = closure.TryReadStorage(m_Facility, out long empty, out _);
            Require(!EntityManager.HasComponent<LandfillPreGrade>(m_Facility) &&
                closure.GetPhase(m_Facility) == LandfillLifecyclePhase.Operating &&
                readsEmpty && empty == 0, "Empty did not return to normal operations.");
            Log($"PRE_GRADE_SMOKE_VERIFIED full={capacity} keepChoice={retained} emptyChoice={empty}");
            m_Deadline = DateTime.UtcNow.AddSeconds(15);
            m_Step = Step.Review;
        }
    }
}
#endif
