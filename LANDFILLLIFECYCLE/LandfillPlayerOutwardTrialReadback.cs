#if LANDFILL_PREPARATION_TRIAL
using System;
using System.IO;
using System.Linq;
using Colossal.Mathematics;
using Game.Areas;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Rendering;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    public sealed partial class LandfillPreparationTrial
    {
        private static bool IsAccessLane(string line) => line.StartsWith("Connection Lane|", StringComparison.Ordinal);
        private DateTime m_NextOutwardLaneCheck;
        private string[] m_LastOutwardLanes = Array.Empty<string>();
        private Entity m_LastRenderedExteriorLayer;

        private void TracePlayerOutwardCoverRendering()
        {
            if (!EntityManager.HasComponent<LandfillCappingPlan>(m_Facility)) return;
            Entity main = EntityManager.GetComponentData<LandfillCappingPlan>(m_Facility).Cover;
            if (!EntityManager.HasComponent<PrefabRef>(main) || !EntityManager.HasComponent<Batch>(main)) return;
            Entity prefab = EntityManager.GetComponentData<PrefabRef>(main).m_Prefab;
            if (prefab == m_LastRenderedExteriorLayer || !EntityManager.HasComponent<RenderedAreaData>(prefab)) return;
            int expectedBatch = EntityManager.GetComponentData<RenderedAreaData>(prefab).m_AboveBatchIndex;
            if (EntityManager.GetComponentData<Batch>(main).m_VisibleCount <= 0) return;
            using var exterior = GetEntityQuery(ComponentType.ReadOnly<LandfillExteriorCover>(),
                ComponentType.ReadOnly<Batch>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>()).ToEntityArray(Allocator.Temp);
            foreach (Entity surface in exterior)
            {
                if (EntityManager.GetComponentData<LandfillExteriorCover>(surface).Facility != m_Facility) continue;
                Batch batch = EntityManager.GetComponentData<Batch>(surface);
                if (batch.m_VisibleCount <= 0 || batch.m_BatchIndex != expectedBatch ||
                    EntityManager.GetComponentData<PrefabRef>(surface).m_Prefab != prefab) continue;
                m_LastRenderedExteriorLayer = prefab;
                string material = World.GetExistingSystemManaged<PrefabSystem>().GetPrefab<PrefabBase>(new PrefabRef(prefab)).name;
                Log($"PLAYER_OUTWARD_RENDERED_LAYER reload={m_Reload} material={material} batch={expectedBatch} visibleExteriorTriangles={batch.m_VisibleCount}");
            }
        }

        private void TracePlayerOutwardAccessLane()
        {
            if (DateTime.UtcNow < m_NextOutwardLaneCheck) return;
            m_NextOutwardLaneCheck = DateTime.UtcNow.AddSeconds(1);
            var lanes = ReadTimedProtected().Where(IsAccessLane).ToArray();
            TracePlayerOutwardCoverRendering();
            if (m_LastOutwardLanes.SequenceEqual(lanes)) return;
            m_LastOutwardLanes = lanes;
            var cover = World.GetExistingSystemManaged<LandfillSurfacePrototype>();
            Log($"PLAYER_OUTWARD_LANE_UPDATE cap={cover.CappingStatus(m_Facility)} lanes={string.Join(" / ", lanes)}");
        }

        private void VerifyPlayerOutwardReadback(bool finished)
        {
            var cover = World.GetExistingSystemManaged<LandfillSurfacePrototype>();
            var closure = World.GetExistingSystemManaged<LandfillClosureSystem>();
            Require(closure.TryReadStorage(m_Facility, out long waste, out long capacity) && waste == capacity,
                "The native graded landfill storage changed.");
            var holds = EntityManager.GetBuffer<LandfillCornerFenceHold>(m_WasteArea, true);
            Require(holds.Length == 1 && holds[0].Replacements.Length >= 3, "The persistent fence route is missing.");
            var hold = holds[0];
            foreach (Entity fence in hold.Replacements)
                Require(EntityManager.Exists(fence) && !EntityManager.HasComponent<Deleted>(fence) &&
                    EntityManager.HasComponent<Owner>(fence) && EntityManager.GetComponentData<Owner>(fence).m_Owner == m_WasteArea,
                    "A saved fence span is missing or has the wrong owner.");
            var previous = File.ReadLines(Output("protected-survey.txt")).Where(IsAccessLane).ToArray();
            var lanes = ReadTimedProtected().Where(IsAccessLane).ToArray();
            Require(previous.Length > 0, "The original access lane was not recorded.");
            bool exact = previous.SequenceEqual(lanes);
            if (!finished) Require(exact, "The stock access lane changed during Pre-capping.");
            if (finished)
            {
                string beforePath = Output("access-lanes-at-close.txt");
                if (!m_Reload) File.WriteAllLines(beforePath, lanes);
                bool matchesCappedSave = m_Reload && File.ReadLines(beforePath).SequenceEqual(lanes);
                bool sameRoute = previous.Length == 1 && lanes.Length == 1 &&
                    ReadCornerCurveHeights(previous[0], out string beforeKey, out _) &&
                    ReadCornerCurveHeights(lanes[0], out string afterKey, out _) && beforeKey == afterKey;
                Log($"PLAYER_OUTWARD_LANE_READBACK reload={m_Reload} count={lanes.Length} exact={exact} horizontalRouteExact={sameRoute} matchesCappedSave={matchesCappedSave} lanes={string.Join(" / ", lanes)}");
            }

            var cells = EntityManager.GetBuffer<LandfillOutwardGradeCell>(m_Facility, true).AsNativeArray().ToArray();
            var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
            var patch = new LandfillOutwardTerrainPatch(m_PhysicalTerrain, terrain, cells, restore: true);
            foreach (var cell in cells)
            {
                int2 local = cell.Pixel - patch.Min;
                Require(patch.After[local.y * patch.Size.x + local.x] == cell.RawBefore + cell.Units,
                    "The native heightmap differs from the approved outward grade.");
            }
            Log($"PLAYER_OUTWARD_NATIVE_READBACK terrainCells={cells.Length} fenceSpans={hold.Replacements.Length} accessLanesExact={exact} fullStorage={waste}");
            if (!finished) return;

            Require(cover.VerifyTimedRatioCover(m_Facility, m_WasteArea, Array.Empty<LandfillGradingMound>(), out Entity grass),
                "The final interior grass cover is missing.");
            Entity grassPrefab = EntityManager.GetComponentData<PrefabRef>(grass).m_Prefab;
            using var exterior = GetEntityQuery(ComponentType.ReadOnly<LandfillExteriorCover>(),
                ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>()).ToEntityArray(Allocator.Temp);
            var matches = exterior.ToArray().Where(entity =>
                EntityManager.GetComponentData<LandfillExteriorCover>(entity).Facility == m_Facility).ToArray();
            Require(matches.Length == 1 && EntityManager.GetComponentData<PrefabRef>(matches[0]).m_Prefab == grassPrefab &&
                !EntityManager.HasComponent<Hidden>(matches[0]) &&
                EntityManager.HasBuffer<Triangle>(matches[0]) &&
                EntityManager.GetBuffer<Triangle>(matches[0], true).Length > 0,
                "The connected exterior surface did not receive the final grass.");
            Log($"PLAYER_OUTWARD_GRASS_READBACK reload={m_Reload} interior=True exterior=True");
            int visibleFenceSpans = 0;
            var cullingIndices = new System.Collections.Generic.HashSet<int>();
            float maxGap = 0;
            for (int i = 0; i < hold.Replacements.Length; i++)
            {
                Entity span = hold.Replacements[i];
                var curve = EntityManager.GetComponentData<Curve>(span).m_Bezier;
                if (i != 0)
                    maxGap = math.max(maxGap, math.distance(
                        EntityManager.GetComponentData<Curve>(hold.Replacements[i - 1]).m_Bezier.d, curve.a));
                if (EntityManager.HasBuffer<MeshBatch>(span) && EntityManager.GetBuffer<MeshBatch>(span, true).Length > 0)
                    visibleFenceSpans++;
                if (EntityManager.HasComponent<CullingInfo>(span))
                {
                    int index = EntityManager.GetComponentData<CullingInfo>(span).m_CullingIndex;
                    Require(index == 0 || cullingIndices.Add(index), "Two fence spans share a live culling index.");
                }
            }
            Require(maxGap < .02f, "The replacement fence route has a geometric gap.");
            Log($"PLAYER_OUTWARD_FENCE_RENDER reload={m_Reload} visibleSpans={visibleFenceSpans}/{hold.Replacements.Length} uniqueCulling={cullingIndices.Count} maxJoinGapM={maxGap:F4}");
            TracePlayerOutwardCoverRendering();
        }
    }
}
#endif
