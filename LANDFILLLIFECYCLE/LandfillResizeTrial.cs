#if LANDFILL_PREPARATION_TRIAL
using System;
using System.IO;
using System.Linq;
using Game.Areas;
using Game.Economy;
using Game.Simulation;
using Game.Tools;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    public sealed partial class LandfillPreparationTrial
    {
        private bool m_ResizePreview, m_ResizeReload;
        private LandfillPreparationProject m_ResizeInitial;
        private float3[] m_ResizeOriginalOutline;
        private LandfillClosureSystem m_ResizeClosure;
        private bool m_ResizeFullLogged;

        private void StartResizeTrial()
        {
            Require(m_Simulation.selectedSpeed == 0, "The disposable city must start paused.");
            m_ResizeClosure = World.GetExistingSystemManaged<LandfillClosureSystem>();
            var surface = World.GetExistingSystemManaged<LandfillSurfacePrototype>();
            m_ResizeOriginalOutline = surface.ReadGradingPolygon(m_Facility, out var area).ToArray();
            Require(m_ResizeClosure.TryReadStorage(m_Facility, out long amount, out long capacity) && amount < capacity,
                "Expected the original underfilled lot before the resize trial.");
            Require(m_Preparation.Execute(m_Facility, "survey", 0) == "Grading requires a full operating landfill." &&
                !m_Preparation.TryRead(m_Facility, out _), "The native fullness gate allowed an underfilled survey.");

            // Seed a pre-resize survey in the disposable session. Restore the resource records before another update runs.
            var storage = EntityManager.GetComponentData<Storage>(area);
            var resources = EntityManager.GetBuffer<Resources>(m_Facility);
            int buildingAmount = EconomyUtils.GetResources(Resource.Garbage, resources);
            string result;
            try
            {
                FillDisposableStorage(area, capacity - amount);
                result = m_Preparation.Execute(m_Facility, "survey", 0);
            }
            finally
            {
                EntityManager.SetComponentData(area, storage);
                resources = EntityManager.GetBuffer<Resources>(m_Facility);
                EconomyUtils.SetResources(Resource.Garbage, resources, buildingAmount);
            }
            Require(m_Preparation.TryRead(m_Facility, out m_ResizeInitial) &&
                m_ResizeInitial.Phase == PreparationPhase.Surveyed, result);
            Require(m_ResizeClosure.TryReadStorage(m_Facility, out long restored, out long liveCapacity) &&
                restored == amount && liveCapacity == capacity, "The original disposable storage values were not restored.");
            File.WriteAllText(Output("resurvey-before.json"), m_Preparation.ReadPanel(m_Facility));
            World.GetExistingSystemManaged<ToolSystem>().selected = m_Facility;
            ShowPreparation();
            Log($"RESIZE_WAITING initialVertices={m_ResizeOriginalOutline.Length} initialArea={m_ResizeInitial.AreaM2:R} initialCapacity={capacity} restoredAmount={restored} underfilledGate=True");
            m_Step = Step.ResizeWaiting;
        }

        private void ReadResizeTrial()
        {
            if (!m_ResizeClosure.TryReadStorage(m_Facility, out long amount, out long capacity) ||
                amount < capacity || capacity == m_ResizeInitial.Capacity) return;
            if (!m_ResizeFullLogged)
            {
                Log($"RESIZE_FULL nativeAmount={amount} nativeCapacity={capacity}");
                m_ResizeFullLogged = true;
            }
            if (!m_Preparation.TryRead(m_Facility, out var surveyed) || surveyed.Revision == m_ResizeInitial.Revision ||
                surveyed.Capacity != capacity || surveyed.Phase != PreparationPhase.Surveyed) return;

            var surface = World.GetExistingSystemManaged<LandfillSurfacePrototype>();
            var fresh = surface.ReadGradingPolygon(m_Facility, out var freshArea);
            Require(freshArea == surveyed.Area && !fresh.SequenceEqual(m_ResizeOriginalOutline) &&
                surveyed.AreaM2 == surface.ConversionArea(m_Facility) && surveyed.AreaM2 != m_ResizeInitial.AreaM2,
                "The refreshed survey does not match the resized native footprint.");
            var recorded = EntityManager.GetBuffer<LandfillPreparationOutline>(m_Facility, true);
            Require(recorded.Length == fresh.Count, "The refreshed survey vertex count differs.");
            for (int i = 0; i < fresh.Count; i++)
                Require(math.all(recorded[i].Position == fresh[i]), "The refreshed survey contains stale coordinates.");
            File.WriteAllText(Output("resurvey-after.json"), m_Preparation.ReadPanel(m_Facility));
            Log($"RESURVEY_VERIFIED vertices={fresh.Count} area={surveyed.AreaM2:R} capacity={surveyed.Capacity} revision={surveyed.Revision} coordinatesExact=True");

            string quoted = m_Preparation.Execute(m_Facility, "quote", (int)PreparationDesign.InnerRim);
            Require(m_Preparation.TryRead(m_Facility, out var quote) && quote.QuotedDesign == PreparationDesign.InnerRim &&
                quote.QuotedRevision == quote.Revision, quoted);
            string accepted = m_Preparation.Execute(m_Facility, "accept", quote.QuotedRevision);
            Require(m_Preparation.TryRead(m_Facility, out var running) && running.Design == PreparationDesign.InnerRim &&
                running.Phase == PreparationPhase.Running, accepted);
            m_Before = ReadBasePatch();
            m_Deadline = DateTime.UtcNow.AddSeconds(110);
            m_Step = Step.ResizeWork;
            m_Simulation.selectedSpeed = 1f;
            Log($"RESIZE_INNER_RIM_STARTED capacity={running.Capacity} wasteM3={running.RimUnits / 10d:F3}");
        }

        private void VerifyResizeGrade()
        {
            Require(m_Preparation.TryRead(m_Facility, out var project), "The recorded grade disappeared.");
            if (project.Phase != PreparationPhase.Ready)
            {
                Require(DateTime.UtcNow < m_Deadline, "The inner-rim move did not complete in normal simulation.");
                return;
            }
            m_Simulation.selectedSpeed = 0f;
            Require(project.Design == PreparationDesign.InnerRim && project.CutWork == -project.RimUnits &&
                project.RimWork == project.RimUnits && project.InteriorWork == 0 &&
                project.Quote(project.Design).RemainingUnits == 0, "The recorded move is not balanced.");
            Require(ReadBasePatch().SequenceEqual(m_Before), "The simulated grade changed native base heights.");
            File.WriteAllText(Output("inner-rim-ready.json"), m_Preparation.ReadPanel(m_Facility));
            Log($"RESIZE_INNER_RIM_READY cutM3={-project.CutWork / 10d:F3} rimM3={project.RimWork / 10d:F3} remainingM3=0 baseExact=True");
            m_Step = Step.Off;
        }

        private void VerifyResizeReload()
        {
            // Load completion can also restore the save's simulation speed. Pause before reading the loaded project.
            m_Simulation.selectedSpeed = 0f;
            Require(m_Preparation.TryRead(m_Facility, out var saved) && saved.Phase == PreparationPhase.Ready &&
                saved.Design == PreparationDesign.InnerRim && saved.CutWork == -saved.RimUnits &&
                saved.RimWork == saved.RimUnits && saved.InteriorWork == 0 && saved.Quote(saved.Design).RemainingUnits == 0,
                "The completed inner-rim ledger did not hold on reload.");
            string panel = m_Preparation.ReadPanel(m_Facility);
            File.WriteAllText(Output("inner-rim-reloaded.json"), panel);
            Require(panel == File.ReadAllText(Output("inner-rim-ready.json")), "The serialized project differs from the completed record.");

            var closure = World.GetExistingSystemManaged<LandfillClosureSystem>();
            Require(closure.TryReadStorage(m_Facility, out long liveAmount, out long liveCapacity) &&
                liveCapacity == saved.Capacity, "Native capacity differs from the recorded resized capacity.");
            var surface = World.GetExistingSystemManaged<LandfillSurfacePrototype>();
            var outline = surface.ReadGradingPolygon(m_Facility, out var area);
            Require(area == saved.Area && surface.ConversionArea(m_Facility) == saved.AreaM2,
                "The live lot or its area differs from the saved resized lot.");
            var recorded = EntityManager.GetBuffer<LandfillPreparationOutline>(m_Facility, true);
            Require(recorded.Length == outline.Count, "The live resized lot vertex count changed.");
            for (int i = 0; i < outline.Count; i++)
                Require(math.all(outline[i].xz == recorded[i].Position.xz), "A live resized lot vertex moved in plan view.");
            Log($"RESIZE_RELOAD_VERIFIED vertices={outline.Count} nativeArea={saved.AreaM2:R} nativeCapacity={liveCapacity} nativeAmount={liveAmount} phase={saved.Phase} design={saved.Design} movedM3={saved.RimWork / 10d:F3} remainingM3=0 panelExact=True nativeOutlineXZExact=True");
            World.GetExistingSystemManaged<ToolSystem>().selected = m_Facility;
            ShowPreparation();
            m_Deadline = DateTime.UtcNow.AddSeconds(45);
            m_Step = Step.ReloadReview;
        }
    }
}
#endif
