#if LANDFILL_PREPARATION_TRIAL
using Game.Areas;
using Game.Prefabs;
using Game.Tools;
using Unity.Entities;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    public partial class LandfillSurfacePrototype
    {
        internal void ResumeCornerCappingTest(Entity facility)
        {
            var preparation = World.GetExistingSystemManaged<LandfillPreparationSystem>();
            Require(CappingSlotAvailable && m_Closure.GetPhase(facility) == LandfillLifecyclePhase.Capping &&
                HasCappingPlan(facility) && EM.GetComponentData<LandfillCappingPlan>(facility).Cover == Entity.Null &&
                FindTagged(facility) == Entity.Null && preparation.TryRead(facility, out var project) &&
                project.Phase == PreparationPhase.Ready && project.CoverQueued,
                "The disposable checkpoint is not at the saved start of Capping.");
            Entity source = Source(facility);
            Require(EM.HasBuffer<LandfillCornerFenceHold>(source), "The saved corner fence record is missing.");
            if (!TileOverrideEnabled(facility)) ToggleTileOverride(facility);
            ArmCoverSequence(facility, staged: true, clearProps: true, LifecycleInputLevel.None,
                ResolveCappingKinds(facility), acceleratePreview: true);
            SetCappingResult(facility, "Multi-stage capping resumed from the saved preparation handoff.");
            ReadMaterials(facility);
        }

        internal void StartTimedRatioCover(Entity facility, bool accelerate) =>
            StartCoverSequence(facility, staged: true, clearProps: true, acceleratePreview: accelerate);

        internal void ConfirmKnownSouthMountainCapConflicts(Entity facility)
        {
            // These are the two surfaces confirmed in the earlier disposable SouthMountainT cap test.
            if (!CanRemovePlacementConflicts || m_PresentedSurfaceConflicts.Count != 2) return;
            foreach (Entity conflict in m_PresentedSurfaceConflicts)
            {
                Entity prefab = EM.GetComponentData<PrefabRef>(conflict).m_Prefab;
                if (!m_Prefabs.TryGetPrefab<PrefabBase>(prefab, out var asset) || asset.name != "Agriculture Surface 01")
                    return;
            }
            ChoosePlacementConflict(facility, 1);
        }

        internal bool VerifyTimedRatioCover(Entity facility, Entity source, LandfillGradingMound[] mounds) =>
            VerifyTimedRatioCover(facility, source, mounds, out _);

        internal bool VerifyTimedRatioCover(Entity facility, Entity source, LandfillGradingMound[] mounds, out Entity cover)
        {
            cover = FindTagged(facility);
            if (!Live(cover) || !TryResolveCover(CoverKind.Grass, out Entity grass) || !IsCover(cover, grass) ||
                EM.HasComponent<Hidden>(cover) || EM.GetComponentData<LandfillTestCover>(cover).Source != source ||
                !Matches(cover, Ring(source))) return false;

            var nodes = EM.GetBuffer<Game.Areas.Node>(cover, true);
            var triangles = EM.GetBuffer<Triangle>(cover, true);
            foreach (var mound in mounds)
            {
                float2 center = mound.Center;
                if (!AreaUtils.IntersectArea(new float3(center.x, 0f, center.y), .02f, nodes, triangles))
                    return false;
                for (int index = 0; index < 8; index++)
                {
                    float angle = index * math.PI / 4f;
                    float2 point = center + new float2(math.cos(angle), math.sin(angle)) * (mound.Radius * .99f);
                    if (!AreaUtils.IntersectArea(new float3(point.x, 0f, point.y), .02f, nodes, triangles))
                        return false;
                }
            }
            return true;
        }
    }
}
#endif
