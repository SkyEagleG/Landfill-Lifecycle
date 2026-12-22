#if LANDFILL_PREPARATION_TRIAL
using Game.Common;
using Game.Net;
using Game.Pathfind;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;

namespace LANDFILLLIFECYCLE
{
    public sealed partial class LandfillPreparationTrial
    {
        private Entity m_ShoulderPreviewOwner;
        private readonly Entity[] m_ShoulderPreviewPieces = new Entity[3];
        private bool m_ShoulderHoverVisible;
        private int m_ShoulderHoverCycles;

        internal void ReplaceShoulderHoverFence(EntityQuery newPreviewLanes)
        {
            if (!m_ShoulderEarlyFenceGuard || m_Step != Step.ShoulderReview || newPreviewLanes.IsEmptyIgnoreFilter) return;
            using var candidates = newPreviewLanes.ToEntityArray(Allocator.Temp);
            Entity stock = Entity.Null;
            Entity previewOwner = Entity.Null;
            foreach (Entity lane in candidates)
            {
                var owner = EntityManager.GetComponentData<Owner>(lane).m_Owner;
                if (!EntityManager.HasComponent<Temp>(owner) || EntityManager.HasComponent<Deleted>(owner) ||
                    !EntityManager.HasBuffer<SubLane>(owner)) continue;
                var preview = EntityManager.GetComponentData<Temp>(owner);
                if (preview.m_Original != m_WasteArea || preview.m_Flags != TempFlags.Select ||
                    EntityManager.GetComponentData<Temp>(lane).m_Flags != TempFlags.Select ||
                    !TryPhysicalFence(lane, owner, out var curve) || !IsPhysicalTarget(curve)) continue;
                if (stock != Entity.Null)
                {
                    Log($"SHOULDER_HOVER_FENCE ambiguous stock preview");
                    return;
                }
                stock = lane;
                previewOwner = owner;
            }
            if (stock == Entity.Null) return;
            foreach (var lane in EntityManager.GetBuffer<SubLane>(previewOwner, true))
                if (lane.m_SubLane == stock) return;

            var pieces = new Entity[m_ShoulderPreviewPieces.Length];
            int count = 0;
            foreach (var reference in EntityManager.GetBuffer<SubLane>(m_WasteArea, true))
            {
                Entity live = reference.m_SubLane;
                if (!EntityManager.HasComponent<LandfillFenceTrialPiece>(live) || EntityManager.HasComponent<Deleted>(live) ||
                    EntityManager.HasComponent<Temp>(live) || EntityManager.GetComponentData<Owner>(live).m_Owner != m_WasteArea) continue;
                int index = EntityManager.GetComponentData<LandfillFenceTrialPiece>(live).Index;
                if ((uint)index >= pieces.Length || pieces[index] != Entity.Null) return;
                pieces[index] = live;
                count++;
            }
            if (count != pieces.Length) return;

            // Keep the native temporary owner and lane archetype so the tool tracks and clears the preview.
            // The saved fence pieces remain owned by the real landfill.
            for (int index = 0; index < pieces.Length; index++)
            {
                Entity live = pieces[index];
                Entity copy = EntityManager.Instantiate(stock);
                var lane = EntityManager.GetComponentData<Lane>(live);
                lane.m_StartNode = new PathNode(previewOwner, lane.m_StartNode.GetLaneIndex());
                lane.m_MiddleNode = new PathNode(previewOwner, lane.m_MiddleNode.GetLaneIndex());
                lane.m_EndNode = new PathNode(previewOwner, lane.m_EndNode.GetLaneIndex());
                EntityManager.SetComponentData(copy, lane);
                EntityManager.SetComponentData(copy, EntityManager.GetComponentData<Curve>(live));
                EntityManager.SetComponentData(copy, new Temp(live, TempFlags.Select));
                if (!EntityManager.HasComponent<Created>(copy)) EntityManager.AddComponent<Created>(copy);
                if (!EntityManager.HasComponent<Updated>(copy)) EntityManager.AddComponent<Updated>(copy);
                m_ShoulderPreviewPieces[index] = copy;
            }
            EntityManager.DestroyEntity(stock);
            m_ShoulderPreviewOwner = previewOwner;
            Log($"SHOULDER_HOVER_FENCE replaced={stock} previewOwner={previewOwner} pieces={count}");
        }

        private int CountVisibleShoulderPreviewPieces()
        {
            if (m_ShoulderPreviewOwner == Entity.Null) return 0;
            int alive = 0;
            int visible = 0;
            foreach (Entity lane in m_ShoulderPreviewPieces)
            {
                if (!EntityManager.Exists(lane) || EntityManager.HasComponent<Deleted>(lane)) continue;
                alive++;
                if (EntityManager.HasComponent<Hidden>(lane) || !EntityManager.HasComponent<Temp>(lane)) continue;
                var original = EntityManager.GetComponentData<Temp>(lane).m_Original;
                if (EntityManager.HasComponent<Curve>(original) &&
                    EntityManager.GetComponentData<Curve>(lane).m_Bezier.Equals(EntityManager.GetComponentData<Curve>(original).m_Bezier))
                    visible++;
            }
            if (alive == 0) m_ShoulderPreviewOwner = Entity.Null;
            return visible;
        }
    }
}
#endif
