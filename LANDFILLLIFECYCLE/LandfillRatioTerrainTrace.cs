#if LANDFILL_PREPARATION_TRIAL
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Colossal.Mathematics;
using Game.Areas;
using Game.Common;
using Game.Prefabs;
using Game.Simulation;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine.Rendering;
using UTime = UnityEngine.Time;
using NativeTerrainArea = Game.Areas.Terrain;

namespace LANDFILLLIFECYCLE
{
    public sealed partial class LandfillPreparationTrial
    {
        private static readonly FieldInfo TerrainCascadeReset =
            typeof(TerrainSystem).GetField("m_CascadeReset", BindingFlags.Instance | BindingFlags.NonPublic);
        private sealed class RatioTracePatch
        {
            public int2 Min, Size;
            public ushort[] Raw;
            public float[] Previous;
            public float[] Full;
        }

        private bool m_RatioTerrainTrace, m_RatioTerrainMutation, m_RatioTerrainCalibration;
        private int m_RatioTraceStage, m_RatioTraceCapacity;
        private Storage m_RatioTraceStorage;
        private Bounds2 m_RatioTraceBounds;
        private RatioTracePatch[] m_RatioTracePatches;

        private void StartRatioTerrainTrace()
        {
            Require(m_Simulation.selectedSpeed == 0f && EntityManager.HasComponent<NativeTerrainArea>(m_WasteArea),
                "The trace requires the paused stock storage terrain.");
            Require(TerrainCascadeReset?.FieldType == typeof(bool), "The native terrain cascade reset field was not found.");
            var cover = EntityManager.GetComponentData<LandfillCappingPlan>(m_Facility).Cover;
            var geometry = EntityManager.GetComponentData<Geometry>(m_WasteArea);
            Entity prefab = EntityManager.GetComponentData<PrefabRef>(m_WasteArea).m_Prefab;
            Entity coverPrefab = EntityManager.GetComponentData<PrefabRef>(cover).m_Prefab;
            var terrainArea = EntityManager.GetComponentData<TerrainAreaData>(prefab);
            int capacity = AreaUtils.CalculateStorageCapacity(geometry, EntityManager.GetComponentData<StorageAreaData>(prefab));
            m_RatioTraceCapacity = capacity;
            m_RatioTraceStorage = EntityManager.GetComponentData<Storage>(m_WasteArea);
            Log($"TERRAIN_TRACE_PREFAB stockTerrain=True amount={m_RatioTraceStorage.m_Amount} workAmount={m_RatioTraceStorage.m_WorkAmount} capacity={capacity} heightOffset={terrainArea.m_HeightOffset:R} absoluteHeight={terrainArea.m_AbsoluteHeight:R} noiseFactor={terrainArea.m_NoiseFactor:R} noiseScale={terrainArea.m_NoiseScale:R} slopeWidth={terrainArea.m_SlopeWidth:R} coverTerrain={EntityManager.HasComponent<NativeTerrainArea>(cover)} coverTerrainData={EntityManager.HasComponent<TerrainAreaData>(coverPrefab)} coverClip={EntityManager.HasComponent<Clip>(cover)}");
            Require(!EntityManager.HasComponent<NativeTerrainArea>(cover) && !EntityManager.HasComponent<Clip>(cover),
                "The grass cover participates in native terrain adjustment and requires a separate isolation step.");

            using var reader = new BinaryReader(File.OpenRead(Output("expected-ratio-terrain.bin")));
            m_RatioTracePatches = new RatioTracePatch[reader.ReadInt32()];
            for (int i = 0; i < m_RatioTracePatches.Length; i++)
            {
                var patch = new RatioTracePatch
                {
                    Min = new int2(reader.ReadInt32(), reader.ReadInt32()),
                    Size = new int2(reader.ReadInt32(), reader.ReadInt32())
                };
                patch.Raw = new ushort[patch.Size.x * patch.Size.y];
                patch.Previous = new float[patch.Raw.Length];
                for (int cell = 0; cell < patch.Raw.Length; cell++)
                {
                    patch.Raw[cell] = reader.ReadUInt16();
                    patch.Previous[cell] = reader.ReadSingle();
                }
                m_RatioTracePatches[i] = patch;
            }
            m_RatioTraceBounds = new Bounds2(geometry.m_Bounds.min.xz - 20f, geometry.m_Bounds.max.xz + 20f);
            File.WriteAllText(Output("terrain-layers.csv"), "stage,patch,x,z,raw,composed,preReloadExpected,gpuRaw\r\n");
            CaptureRatioTerrainTrace("loaded");
            m_RatioTraceStage = 0;
            QueueRatioTerrainRefresh();
            m_Step = Step.RatioTerrainTrace;
        }

        private void QueueRatioTerrainRefresh()
        {
            m_PhysicalTerrain.OnAreaChanged(in m_RatioTraceBounds);
            // The native area draw list is cached. Recollect it as on a fresh map before sampling.
            TerrainCascadeReset.SetValue(m_PhysicalTerrain, true);
            m_CheckFrame = UTime.frameCount + 30;
        }

        private void AdvanceRatioTerrainTrace()
        {
            Require(m_Simulation.selectedSpeed == 0f, "The trace must stay paused.");
            if (m_RatioTerrainCalibration)
            {
                AdvanceRatioTerrainCalibration();
                return;
            }
            switch (m_RatioTraceStage++)
            {
                case 0:
                    CaptureRatioTerrainTrace("refresh-full");
                    m_RatioTerrainMutation = true;
                    var originalFill = m_RatioTraceStorage;
                    // The guarded pre-grading SouthMountainT fixture recorded this starting waste amount.
                    originalFill.m_Amount = 6251500;
                    EntityManager.SetComponentData(m_WasteArea, originalFill);
                    QueueRatioTerrainRefresh();
                    break;
                case 1:
                    CaptureRatioTerrainTrace("prior-fill");
                    EntityManager.SetComponentData(m_WasteArea, m_RatioTraceStorage);
                    EntityManager.RemoveComponent<NativeTerrainArea>(m_WasteArea);
                    QueueRatioTerrainRefresh();
                    break;
                case 2:
                    CaptureRatioTerrainTrace("stock-terrain-off");
                    RestoreRatioTerrainTrace();
                    break;
                case 3:
                    FinishRatioTerrainTrace();
                    break;
            }
        }

        private void AdvanceRatioTerrainCalibration()
        {
            const int first = 79, last = 84;
            int previousPercent = first + m_RatioTraceStage - 1;
            if (m_RatioTraceStage == 0) CaptureRatioTerrainTrace("refresh-full");
            else if (previousPercent <= last) CaptureRatioTerrainTrace($"fill-{previousPercent}");
            else { FinishRatioTerrainTrace(); return; }

            m_RatioTraceStage++;
            int nextPercent = previousPercent + 1;
            if (nextPercent > last) { RestoreRatioTerrainTrace(); return; }
            m_RatioTerrainMutation = true;
            var storage = m_RatioTraceStorage;
            storage.m_Amount = checked((int)((long)m_RatioTraceCapacity * nextPercent / 100 + 1));
            EntityManager.SetComponentData(m_WasteArea, storage);
            QueueRatioTerrainRefresh();
        }

        private void FinishRatioTerrainTrace()
        {
            CaptureRatioTerrainTrace("restored-full");
            var baseline = File.ReadAllLines(Output("protected-timed.txt"));
            var observed = ReadTimedProtected();
            if (!observed.SequenceEqual(baseline))
            {
                File.WriteAllLines(Output("protected-after-in-memory-test.txt"), observed);
                Log($"TERRAIN_TRACE native objects adjusted to transient terrain. Baseline records={baseline.Length}, current records={observed.Length}. No city save will be written.");
            }
            m_Deadline = DateTime.UtcNow.AddSeconds(12);
            m_Step = Step.ReloadReview;
        }

        private void RestoreRatioTerrainTrace()
        {
            if (!EntityManager.HasComponent<NativeTerrainArea>(m_WasteArea))
                EntityManager.AddComponent<NativeTerrainArea>(m_WasteArea);
            EntityManager.SetComponentData(m_WasteArea, m_RatioTraceStorage);
            m_RatioTerrainMutation = false;
            QueueRatioTerrainRefresh();
        }

        private void CaptureRatioTerrainTrace(string stage)
        {
            var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
            var cascade = m_PhysicalTerrain.GetCascadeTexture();
            using var output = File.AppendText(Output("terrain-layers.csv"));
            for (int index = 0; index < m_RatioTracePatches.Length; index++)
            {
                var patch = m_RatioTracePatches[index];
                m_PhysicalRecord.PatchMin = patch.Min;
                m_PhysicalRecord.PatchSize = patch.Size;
                Require(ReadPhysicalRaw().SequenceEqual(patch.Raw), "The base heightmap changed during diagnostic sampling.");
                float[] heights = ReadPhysicalHeights(ref terrain);
                patch.Full ??= heights;
                var request = AsyncGPUReadback.Request(cascade, 0, patch.Min.x, patch.Size.x,
                    patch.Min.y, patch.Size.y, TerrainSystem.baseLod, 1);
                request.WaitForCompletion();
                Require(!request.hasError, "Unable to read the composed GPU heightmap.");
                var gpu = request.GetData<ushort>();
                float oldMax = 0, fullMax = 0, gpuMax = 0, baseMax = 0;
                for (int cell = 0; cell < heights.Length; cell++)
                {
                    int x = patch.Min.x + cell % patch.Size.x, z = patch.Min.y + cell / patch.Size.x;
                    float gpuHeight = gpu[cell] / terrain.scale.y - terrain.offset.y;
                    float rawHeight = patch.Raw[cell] / terrain.scale.y - terrain.offset.y;
                    oldMax = math.max(oldMax, math.abs(heights[cell] - patch.Previous[cell]));
                    fullMax = math.max(fullMax, math.abs(heights[cell] - patch.Full[cell]));
                    gpuMax = math.max(gpuMax, math.abs(heights[cell] - gpuHeight));
                    baseMax = math.max(baseMax, math.abs(heights[cell] - rawHeight));
                    output.WriteLine(FormattableString.Invariant($"{stage},{index + 1},{x},{z},{patch.Raw[cell]},{heights[cell]:R},{patch.Previous[cell]:R},{gpu[cell]}"));
                }
                Log($"TERRAIN_TRACE stage={stage} patch={index + 1} fromPreReloadM={oldMax:F5} fromLoadedM={fullMax:F5} fromBaseM={baseMax:F5} cpuGpuM={gpuMax:F5}");
            }
        }
    }
}
#endif
