#if LANDFILL_PREPARATION_TRIAL
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Colossal.Mathematics;
using Colossal.Serialization.Entities;
using Game.Areas;
using Game.Common;
using Game.Net;
using Game.Pathfind;
using Game.Prefabs;
using Game.Rendering;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UTime = UnityEngine.Time;
using SubLane = Game.Net.SubLane;

namespace LANDFILLLIFECYCLE
{
    internal enum TimedPreparationStage { Surveyed, Open, Surfaces, Fenced, Graded, StockReplaced }

    public struct LandfillTimedPreparation : IComponentData, ISerializable
    {
        internal TimedPreparationStage Stage;
        internal uint RemainingTicks;

        public void Serialize<T>(T writer) where T : IWriter
        {
            writer.Write((int)Stage);
            writer.Write(RemainingTicks);
        }

        public void Deserialize<T>(T reader) where T : IReader
        {
            reader.Read(out int stage);
            Stage = (TimedPreparationStage)stage;
            reader.Read(out RemainingTicks);
        }
    }

    public struct LandfillTimedSection : IBufferElementData, ISerializable
    {
        internal int Edge;
        internal float2 Rim, Along, Outward;
        internal Bezier4x3 Stock;
        internal float Start, End;

        public void Serialize<T>(T writer) where T : IWriter
        {
            writer.Write(Edge);
            writer.Write(Rim); writer.Write(Along); writer.Write(Outward);
            writer.Write(Stock.a); writer.Write(Stock.b); writer.Write(Stock.c); writer.Write(Stock.d);
            writer.Write(Start); writer.Write(End);
        }

        public void Deserialize<T>(T reader) where T : IReader
        {
            reader.Read(out Edge);
            reader.Read(out Rim); reader.Read(out Along); reader.Read(out Outward);
            reader.Read(out Stock.a); reader.Read(out Stock.b); reader.Read(out Stock.c); reader.Read(out Stock.d);
            reader.Read(out Start); reader.Read(out End);
        }
    }

    public struct LandfillTimedFencePiece : IComponentData, ISerializable
    {
        internal int Section, Span;
        public void Serialize<T>(T writer) where T : IWriter { writer.Write(Section); writer.Write(Span); }
        public void Deserialize<T>(T reader) where T : IReader { reader.Read(out Section); reader.Read(out Span); }
    }

    public struct LandfillTimedSurface : IComponentData, ISerializable
    {
        internal Entity Facility;
        internal int Section;
        public void Serialize<T>(T writer) where T : IWriter { writer.Write(Facility); writer.Write(Section); }
        public void Deserialize<T>(T reader) where T : IReader { reader.Read(out Facility); reader.Read(out Section); }
    }

    public sealed partial class LandfillPreparationTrial
    {
        private const uint TimedStageTicks = 48;
        private const int TimedSectionCount = 2;
        private const float TimedHalfSpan = 8f;
        private bool m_TimedTrial, m_TimedReload, m_TimedButton;
        private LandfillPreparationDraft m_ApprovedTimedDraft;
        internal string TimedButtonStatus { get; private set; } = "";
        private LandfillTimedSection[] m_TimedSections;
        private Entity m_TimedWasteSurface;
        private int m_TimedSurfaceIndex, m_TimedBlocked;
        private uint m_TimedLastTick;
        private DateTime m_TimedClockDeadline;
        private string TimedSaveName => m_TimedRatio ? "South MountainT - Refreshed Ratio and Mounds Capped" :
            m_TimedButton ? "South MountainT - Begin Pre-capping Complete" : m_TimedReload
            ? "South MountainT - Timed Pre-capping Complete" : "South MountainT - Timed Pre-capping Midpoint";
        private string TimedFile(int section, string kind) => Output($"section-{section + 1}-{kind}.bin");

        private void StartTimedPreparation()
        {
            m_PhysicalTerrain = World.GetExistingSystemManaged<TerrainSystem>();
            m_PhysicalWater = World.GetExistingSystemManaged<WaterSystem>();
            World.GetExistingSystemManaged<LandfillSurfacePrototype>().ReadGradingPolygon(m_Facility, out m_WasteArea);
            Require(EntityManager.Exists(m_WasteArea) && EntityManager.HasComponent<Game.Areas.Terrain>(m_WasteArea),
                "The test landfill's storage lot or terrain is unavailable.");
            if (m_CornerEnlarge && !m_LargerLotApplied)
            {
                StartLargerCornerLot();
                return;
            }
            if (m_TimedRatioReload)
            {
                VerifyRatioReload();
                return;
            }
            var prefabs = World.GetExistingSystemManaged<PrefabSystem>();
            Require(prefabs.TryGetPrefab(new PrefabID(nameof(SurfacePrefab), PhysicalSurfacePrefab), out var asset) &&
                asset is SurfacePrefab, "The native landfill surface prefab is unavailable.");
            m_TimedWasteSurface = m_ShoulderPrefab = prefabs.GetEntity(asset);
            m_ShoulderLayer = SurfaceLayer.Above;
            if (m_TimedReload)
            {
                var plan = EntityManager.GetComponentData<LandfillTimedPreparation>(m_Facility);
                m_TimedSections = EntityManager.GetBuffer<LandfillTimedSection>(m_Facility, true).ToNativeArray(Allocator.Temp).ToArray();
                Require(plan.Stage == TimedPreparationStage.Surfaces && plan.RemainingTicks > 0 &&
                    m_TimedSections.Length == TimedSectionCount, "The saved midpoint is missing its plan or stage timer.");
                VerifyTimedFences(outward: false);
                VerifyTimedSurfaces();
                VerifyTimedTerrain(graded: false);
                Log($"TIMED_MIDPOINT_RELOADED sections={m_TimedSections.Length} ticks={plan.RemainingTicks} surfaces=2 flanks=4 gapExact=True baseExact=True");
                ResumeTimedClock();
                return;
            }
            Require(!EntityManager.HasComponent<LandfillTimedPreparation>(m_Facility), "The source checkpoint already contains a timed plan.");
            if (m_TimedButton)
            {
                PrepareTimedButtonTrial();
                return;
            }
            Require(m_Preparation.QueuePhysicalPlatSurvey(m_Facility, m_WasteArea, protectBelowSurfaces: true),
                "The trial could not start the plat survey.");
            m_Deadline = DateTime.UtcNow.AddSeconds(90);
            m_Step = Step.TimedSurvey;
        }

        private void ReadTimedSurvey()
        {
            Require(DateTime.UtcNow < m_Deadline, "The trial plat survey timed out.");
            if (m_Preparation.PlatSurveyProgress > 0) return;
            Require(m_Preparation.PlatSurveyMessage(m_Facility).StartsWith("Plat survey complete", StringComparison.Ordinal),
                m_Preparation.PlatSurveyMessage(m_Facility));
            if (m_TimedRatio)
            {
                PlanTimedRatioWork();
                return;
            }
            var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
            var water = m_PhysicalWater.GetSurfaceData(out var pendingWater);
            pendingWater.Complete();
            var nodes = EntityManager.GetBuffer<Game.Areas.Node>(m_WasteArea, true);
            var triangles = EntityManager.GetBuffer<Triangle>(m_WasteArea, true);
            var outline = new float2[nodes.Length];
            for (int i = 0; i < outline.Length; i++) outline[i] = nodes[i].m_Position.xz;
            float winding = 0f;
            for (int i = 0; i < outline.Length; i++)
            {
                float2 a = outline[i], b = outline[(i + 1) % outline.Length];
                winding += a.x * b.y - a.y * b.x;
            }
            Require(math.abs(winding) > 1f && water.isCreated && water.hasDepths, "The trial outline or water survey is invalid.");

            var approved = new List<LandfillTimedSection>(TimedSectionCount);
            var sites = new List<(int edge, float2 rim, float2 along)>();
            for (int i = 0; i < outline.Length; i++)
            {
                float2 a = outline[i], delta = outline[(i + 1) % outline.Length] - a;
                float length = math.length(delta);
                if (length < .1f) continue;
                float2 along = delta / length;
                if (m_TimedButton)
                {
                    if (m_ApprovedTimedDraft.Choices[i * 3] == 0) continue;
                    LandfillPreparationSystem.ReadGradingEdgeRange(m_ApprovedTimedDraft.Choices[i * 3 + 2],
                        length, out float start, out float end);
                    float half = (end - start) / 2f - math.min(3f, (end - start) * .12f);
                    Require(half >= TimedHalfSpan, $"The approved subsection on Edge {i + 1} is too short for the preview fence span.");
                    sites.Add((i, a + along * ((start + end) / 2f), along));
                    continue;
                }
                if (length < 32f) continue;
                for (float station = 16f; station <= length - 16f; station += 8f)
                    sites.Add((i, a + along * station, along));
            }
            // The button uses only the exact approved subsection centers. The old QA runner still searches for a fixture.
            var anchor = new float2(-45.1285f, -1719.039f);
            IEnumerable<(int edge, float2 rim, float2 along)> candidates = m_TimedButton
                ? sites : sites.OrderBy(value => math.distancesq(value.rim, anchor));
            foreach (var site in candidates)
            {
                if (approved.Any(section => section.Edge == site.edge || math.distance(section.Rim, site.rim) < 42f)) continue;
                var outward = new float2(site.along.y, -site.along.x) * math.sign(winding);
                if (!m_Preparation.PhysicalTrialStripClear(m_Facility, site.rim, site.along, outward,
                    TimedHalfSpan + 2f, PhysicalRun + 1f, out _) ||
                    !PhysicalRibbonDry(ref water, site.rim, site.along, outward)) continue;
                var section = new LandfillTimedSection { Edge = site.edge, Rim = site.rim, Along = site.along, Outward = outward };
                GetTimedPixels(section, ref terrain, out var cut, out var near, out var far);
                if (near.Equals(far) ||
                    !AreaUtils.IntersectArea(AtPhysicalPoint(PhysicalWorld(ref terrain, cut)), .05f, nodes, triangles) ||
                    AreaUtils.IntersectArea(AtPhysicalPoint(PhysicalWorld(ref terrain, near)), .05f, nodes, triangles) ||
                    AreaUtils.IntersectArea(AtPhysicalPoint(PhysicalWorld(ref terrain, far)), .05f, nodes, triangles)) continue;
                if (!TryPlanTimedFence(ref section)) continue;
                approved.Add(section);
                if (!m_TimedButton && approved.Count == TimedSectionCount) break;
            }
            Require(approved.Count == (m_TimedButton ? sites.Count : TimedSectionCount),
                "A requested section is obstructed, too close to another section, wet, or missing a matching stock fence.");
            m_TimedSections = approved.ToArray();
            // Resolve every material before opening any fence sections.
            foreach (var section in m_TimedSections) SelectTimedSurfaceMaterial(section);
            var buffer = EntityManager.AddBuffer<LandfillTimedSection>(m_Facility);
            foreach (var section in approved) buffer.Add(section);
            File.WriteAllLines(Output("protected-timed.txt"), ReadTimedProtected());
            RecordTimedGaps(outline, verify: false);
            for (int index = 0; index < m_TimedSections.Length; index++)
            {
                var section = m_TimedSections[index];
                SetTimedPatch(section, ref terrain, out _, out _, out _);
                File.WriteAllBytes(TimedFile(index, "base-before"), PhysicalBytes(ReadPhysicalRaw()));
                Log($"TIMED_SECTION section={index + 1} edge={section.Edge + 1} rim={section.Rim} run={PhysicalRun} fenceFrom={section.Stock.a} fenceTo={section.Stock.d}");
            }
            FocusWasteRibbon(AtPhysicalPoint(m_TimedSections[0].Rim));
            Log($"TIMED_SURVEY sections={m_TimedSections.Length} approvedObstacleRemovals=0");
            CommitTimedStage(TimedPreparationStage.Surveyed);
            ResumeTimedClock();
        }

        private void CommitTimedStage(TimedPreparationStage stage, uint remainingTicks = TimedStageTicks)
        {
            var plan = new LandfillTimedPreparation { Stage = stage, RemainingTicks = remainingTicks };
            if (EntityManager.HasComponent<LandfillTimedPreparation>(m_Facility)) EntityManager.SetComponentData(m_Facility, plan);
            else EntityManager.AddComponentData(m_Facility, plan);
            Log($"TIMED_STAGE stage={stage} waitTicks={remainingTicks} frame={m_Simulation.frameIndex}");
            if (m_TimedButton)
            {
                TimedButtonStatus = stage switch
                {
                    TimedPreparationStage.Surveyed when m_ApprovedCornerFinish => "The approved grading plan has been checked. Preparing to open the expansion fence.",
                    TimedPreparationStage.Surveyed => m_TimedRatio
                        ? "The inward cut and saved mound footprints have been verified. Grading will start after the preparation timer."
                        : "The approved sections have been verified. Preparing to open the fence.",
                    TimedPreparationStage.Open => "Expansion fence sections opened. Preparing to replace the remaining stock fence.",
                    TimedPreparationStage.StockReplaced => "Remaining landfill fence replaced in place. Preparing the approved surfaces.",
                    TimedPreparationStage.Surfaces => "Surfaces placed. Preparing the new perimeter fence.",
                    TimedPreparationStage.Fenced => "Perimeter fence installed. Grading the approved sections.",
                    _ => "Grading complete. Verifying the terrain, fence and access gap."
                };
            }
        }

        private void ResumeTimedClock()
        {
            m_TimedLastTick = m_Simulation.frameIndex;
            m_TimedClockDeadline = DateTime.UtcNow.AddSeconds(60);
            m_Simulation.selectedSpeed = 1f;
            m_Step = Step.TimedWork;
        }

        private void AdvanceTimedPreparation()
        {
            if (m_ApprovedCornerFinish)
            {
                if (m_Simulation.selectedSpeed != 0f)
                {
                    Log($"CORNER_PAUSE_REASSERT speed={m_Simulation.selectedSpeed} surveyFrame={m_TimedLastTick} frame={m_Simulation.frameIndex}");
                    m_Simulation.selectedSpeed = 0f;
                }
                Require(m_Simulation.frameIndex == m_TimedLastTick,
                    "The disposable simulation advanced during timed corner work. The surveyed terrain may have changed.");
                if (DateTime.UtcNow < m_CornerPhaseReadyAt) return;
            }
            var plan = EntityManager.GetComponentData<LandfillTimedPreparation>(m_Facility);
            if (plan.RemainingTicks > 0)
            {
                Require(DateTime.UtcNow < m_TimedClockDeadline, "The preparation simulation timer could not finish.");
                uint now = m_Simulation.frameIndex;
                uint elapsed = unchecked(now - m_TimedLastTick);
                if (elapsed == 0) return;
                m_TimedLastTick = now;
                plan.RemainingTicks -= math.min(elapsed, plan.RemainingTicks);
                EntityManager.SetComponentData(m_Facility, plan);
                if (plan.RemainingTicks > 0) return;
                m_Simulation.selectedSpeed = 0f;
                m_CheckFrame = UTime.frameCount + 5;
                return;
            }

            if (m_TimedRatio)
            {
                AdvanceTimedRatioWork(plan.Stage);
                return;
            }
            switch (plan.Stage)
            {
                case TimedPreparationStage.Surveyed:
                    OpenTimedFences();
                    CommitTimedStage(TimedPreparationStage.Open);
                    ResumeTimedClock();
                    break;
                case TimedPreparationStage.Open:
                    VerifyTimedFences(outward: false);
                    ReplaceUntouchedTimedStock();
                    CommitTimedStage(TimedPreparationStage.StockReplaced);
                    ResumeTimedClock();
                    break;
                case TimedPreparationStage.StockReplaced:
                    VerifyTimedFences(outward: false);
                    StartTimedSurface(0);
                    break;
                case TimedPreparationStage.Surfaces:
                    VerifyTimedFences(outward: false);
                    VerifyTimedSurfaces();
                    CloseTimedFences();
                    CommitTimedStage(TimedPreparationStage.Fenced);
                    ResumeTimedClock();
                    break;
                case TimedPreparationStage.Fenced:
                    VerifyTimedFences(outward: true);
                    ApplyTimedTerrain();
                    CommitTimedStage(TimedPreparationStage.Graded);
                    ResumeTimedClock();
                    break;
                case TimedPreparationStage.Graded:
                    VerifyTimedFences(outward: true);
                    VerifyTimedSurfaces();
                    VerifyTimedTerrain(graded: true);
                    Log($"TIMED_FINAL sections={m_TimedSections.Length} surfaces={m_TimedSections.Length} curves={3 * m_TimedSections.Length} stockBlocked={m_TimedBlocked} accessGapExact=True nativeOutlineExact=True");
                    SaveCopy();
                    break;
            }
        }

        private void StartTimedSurface(int index)
        {
            m_TimedSurfaceIndex = index;
            SelectTimedSurfaceMaterial(m_TimedSections[index]);
            m_ShoulderRing = TimedSurfaceRing(m_TimedSections[index]);
            m_ShoulderTools = World.GetExistingSystemManaged<ToolSystem>();
            m_ShoulderTools.selected = Entity.Null;
            Require(m_ShoulderTools.activeTool is DefaultToolSystem, "Another tool interrupted timed surface placement.");
            if (m_TimedButton)
            {
                Require(World.GetExistingSystemManaged<LandfillSurfacePrototype>()
                    .NoCompetingTimedDefinitions(Entity.Null, allowActiveSelections: true),
                    "Another tool has a pending edit. Clear it before starting timed placement.");
                m_TimedClockDeadline = DateTime.UtcNow.AddSeconds(12);
            }
            m_ShoulderTool = World.GetOrCreateSystemManaged<LandfillSurfaceTool>();
            m_ShoulderTools.activeTool = m_ShoulderTool;
            m_CheckFrame = UTime.frameCount + 12;
            m_Step = Step.ShoulderEmit;
        }

        private void CompleteTimedSurface()
        {
            EntityManager.AddComponentData(m_ShoulderEntity,
                new LandfillTimedSurface { Facility = m_Facility, Section = m_TimedSurfaceIndex });
            if (EntityManager.HasComponent<LandfillPreparationDraft>(m_Facility))
            {
                var choices = EntityManager.GetComponentData<LandfillPreparationDraft>(m_Facility).Choices;
                int edge = m_TimedSections[m_TimedSurfaceIndex].Edge;
                if (edge >= 0 && edge * 3 < choices.Length && (choices[edge * 3] == 2 || choices[edge * 3] == 4))
                    World.GetExistingSystemManaged<LandfillSurfacePrototype>().RegisterExteriorCover(
                        m_ShoulderEntity, m_Facility, edge, corner: false, dirt: choices[edge * 3] == 2);
            }
            string material = m_ShoulderPrefab == m_TimedWasteSurface ? "waste" : "dirt";
            Log($"TIMED_SURFACE section={m_TimedSurfaceIndex + 1} material={material} layer={m_ShoulderLayer} area={EntityManager.GetComponentData<Geometry>(m_ShoulderEntity).m_SurfaceArea:F2}");
            if (m_TimedSurfaceIndex + 1 < m_TimedSections.Length)
            {
                StartTimedSurface(m_TimedSurfaceIndex + 1);
                return;
            }
            VerifyTimedSurfaces();
            VerifyTimedFences(outward: false);
            VerifyTimedTerrain(graded: false);
            CommitTimedStage(TimedPreparationStage.Surfaces);
            if (m_TimedButton) ResumeTimedClock();
            else SaveCopy();
        }

        internal static float2[] TimedSurfaceRing(LandfillTimedSection section)
        {
            var r = section.Rim;
            var a = section.Along;
            var b = section.Outward;
            return new[] { r - 7f * a - 2.5f * b, r + 7f * a - 2.5f * b, r + 7f * a + b,
                r + 4f * a + 9.5f * b, r - 4f * a + 9.5f * b, r - 7f * a + b };
        }

        private void SelectTimedSurfaceMaterial(LandfillTimedSection section)
        {
            m_ShoulderPrefab = m_TimedWasteSurface;
            if (!EntityManager.HasComponent<LandfillPreparationDraft>(m_Facility)) return;
            var draft = EntityManager.GetComponentData<LandfillPreparationDraft>(m_Facility);
            int choice = section.Edge * 3;
            if (choice < 0 || choice >= draft.Choices.Length || draft.Choices[choice] != 2) return;
            Require(World.GetExistingSystemManaged<LandfillSurfacePrototype>().TryResolveGradingDirt(out var dirt),
                "The dirt surface prefab is unavailable for the approved outward shoulder.");
            m_ShoulderPrefab = dirt;
        }

        private void VerifyTimedSurfaces()
        {
            using var surfaces = GetEntityQuery(ComponentType.ReadOnly<LandfillTimedSurface>(),
                ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>()).ToEntityArray(Allocator.Temp);
            var matched = new bool[m_TimedSections.Length];
            foreach (var entity in surfaces)
            {
                var owner = EntityManager.GetComponentData<LandfillTimedSurface>(entity);
                if (owner.Facility != m_Facility) continue;
                Require((uint)owner.Section < matched.Length && !matched[owner.Section], "An owned shoulder surface was duplicated.");
                SelectTimedSurfaceMaterial(m_TimedSections[owner.Section]);
                m_ShoulderRing = TimedSurfaceRing(m_TimedSections[owner.Section]);
                Require(IsShoulderSurface(entity) && EntityManager.GetBuffer<Triangle>(entity, true).Length > 0,
                    "A native shoulder surface is missing or invalid.");
                matched[owner.Section] = true;
            }
            Require(matched.All(value => value), "Both approved native shoulder surfaces must exist.");
        }

        private static void GetTimedPixels(LandfillTimedSection section, ref TerrainHeightData terrain,
            out int2 cut, out int2 near, out int2 far)
        {
            cut = PhysicalPixel(ref terrain, section.Rim - section.Outward * 9f);
            near = PhysicalPixel(ref terrain, section.Rim + section.Outward * 5f);
            far = PhysicalPixel(ref terrain, section.Rim + section.Outward * 9f);
        }

        private void SetTimedPatch(LandfillTimedSection section, ref TerrainHeightData terrain,
            out int2 cut, out int2 near, out int2 far)
        {
            GetTimedPixels(section, ref terrain, out cut, out near, out far);
            int2 min = math.min(cut, math.min(near, far)) - 2;
            int2 max = math.max(cut, math.max(near, far)) + 2;
            Require(math.all(min > 0) && math.all(max < terrain.resolution.xz - 1), "A timed terrain patch exceeds map bounds.");
            m_PhysicalRecord.PatchMin = min;
            m_PhysicalRecord.PatchSize = max - min + 1;
        }

        private void ApplyTimedTerrain()
        {
            VerifyTimedTerrain(graded: false);
            for (int i = 0; i < m_TimedSections.Length; i++)
            {
                var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
                SetTimedPatch(m_TimedSections[i], ref terrain, out var cut, out var near, out var far);
                ushort[] before = ReadPhysicalRaw();
                float[] composedBefore = ReadPhysicalHeights(ref terrain);
                m_PhysicalRawAfter = (ushort[])before.Clone();
                int nearRise = (int)math.round(.45f * terrain.scale.y), farRise = (int)math.round(.25f * terrain.scale.y);
                ChangePhysicalPixel(cut, -(nearRise + farRise));
                ChangePhysicalPixel(near, nearRise);
                ChangePhysicalPixel(far, farRise);
                WritePhysicalTerrain(m_PhysicalRawAfter);
                File.WriteAllBytes(TimedFile(i, "base-after"), PhysicalBytes(m_PhysicalRawAfter));
                var composed = new byte[composedBefore.Length * sizeof(float)];
                Buffer.BlockCopy(composedBefore, 0, composed, 0, composed.Length);
                File.WriteAllBytes(TimedFile(i, "composed-before"), composed);
            }
        }

        private void VerifyTimedTerrain(bool graded)
        {
            for (int i = 0; i < m_TimedSections.Length; i++)
            {
                var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
                SetTimedPatch(m_TimedSections[i], ref terrain, out _, out _, out _);
                var actual = ReadPhysicalRaw();
                Require(PhysicalBytes(actual).SequenceEqual(File.ReadAllBytes(TimedFile(i, graded ? "base-after" : "base-before"))),
                    "A timed terrain patch differs from the recorded work.");
                if (!graded) continue;
                var original = File.ReadAllBytes(TimedFile(i, "base-before"));
                var composed = ReadPhysicalHeights(ref terrain);
                var composedBefore = File.ReadAllBytes(TimedFile(i, "composed-before"));
                double cut = 0d, fill = 0d;
                for (int p = 0; p < actual.Length; p++)
                {
                    float delta = composed[p] - BitConverter.ToSingle(composedBefore, p * sizeof(float));
                    float intended = (actual[p] - BitConverter.ToUInt16(original, p * sizeof(ushort))) / terrain.scale.y;
                    Require(math.abs(delta - intended) < .02f, "Native terrain did not retain the balanced cut and fill.");
                    cut += math.max(-delta, 0f);
                    fill += math.max(delta, 0f);
                }
                double cellArea = 1d / (terrain.scale.x * terrain.scale.z);
                Require(cut > 0 && fill > 0 && Math.Abs(cut - fill) * cellArea < .05d, "The grade does not balance.");
                Log($"TIMED_GRADE section={i + 1} cutM3={cut * cellArea:F4} fillM3={fill * cellArea:F4}");
            }
        }
    }
}
#endif
