#if LANDFILL_PREPARATION_TRIAL
using System;
using System.Linq;
using Game.Areas;
using Game.Common;
using Game.Prefabs;
using Game.Rendering;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using AreaLane = Game.Net.AreaLane;
using SubLane = Game.Net.SubLane;
using UTime = UnityEngine.Time;

namespace LANDFILLLIFECYCLE
{
    public sealed partial class LandfillPreparationTrial
    {
        private const string ShoulderSaveName = "South MountainT - Edge 9 Surface Overlap Trial";
        private const float ShoulderOverlap = 1.25f;
        private bool m_ShoulderTrial, m_ShoulderReload;
        private bool m_ShoulderCompare;
        private bool m_ShoulderEarlyFenceGuard;
        private SurfaceLayer m_ShoulderLayer;
        private float TrialOverlap => m_ShoulderCompare ? 2.5f : ShoulderOverlap;
        private string ShoulderTrialSaveName => m_ShoulderCompare
            ? $"South MountainT - Edge 9 Wide {m_ShoulderLayer} Trial" : ShoulderSaveName;
        private Entity m_ShoulderPrefab, m_ShoulderDefinition, m_ShoulderEntity;
        private float2[] m_ShoulderRing;
        private ToolSystem m_ShoulderTools;
        private LandfillSurfaceTool m_ShoulderTool;
        private bool m_ShoulderLiveStarted, m_ShoulderLiveFinished;
        private int m_LastShoulderHoverState = -1;

        internal void BlockNewShoulderStockFence(EntityQuery newAreaLanes)
        {
            if (!m_ShoulderEarlyFenceGuard || m_Step != Step.ShoulderReview || newAreaLanes.IsEmptyIgnoreFilter) return;
            using var candidates = newAreaLanes.ToEntityArray(Allocator.Temp);
            Entity match = Entity.Null;
            foreach (Entity lane in candidates)
            {
                if (!TryPhysicalFence(lane, out var curve) || !IsPhysicalTarget(curve)) continue;
                if (match != Entity.Null)
                {
                    Log($"SHOULDER_FENCE_GUARD ambiguous stock candidates");
                    return;
                }
                match = lane;
            }
            if (match == Entity.Null) return;
            foreach (var reference in EntityManager.GetBuffer<Game.Net.SubLane>(m_WasteArea, true))
            {
                if (reference.m_SubLane != match) continue;
                Log($"SHOULDER_FENCE_GUARD candidate already registered");
                return;
            }

            // This lane has just been created by the area barrier. Nothing owns a reference to it yet.
            EntityManager.DestroyEntity(match);
            Log($"SHOULDER_FENCE_GUARD blocked={++m_PhysicalFenceMarks} entity={match} frame={UTime.frameCount}");
        }

        internal void HoldShoulderFence()
        {
            if (m_Step != Step.ShoulderReview || !m_ShoulderReload || m_ShoulderCompare ||
                !EntityManager.HasBuffer<Game.Net.SubLane>(m_WasteArea)) return;
            int pieces = 0;
            Entity stock = Entity.Null;
            foreach (var reference in EntityManager.GetBuffer<Game.Net.SubLane>(m_WasteArea, true))
            {
                var entity = reference.m_SubLane;
                if (!EntityManager.Exists(entity) || EntityManager.HasComponent<Deleted>(entity)) continue;
                if (EntityManager.HasComponent<LandfillFenceTrialPiece>(entity)) pieces++;
                if (!TryPhysicalFence(entity, out var curve) || !IsPhysicalTarget(curve)) continue;
                if (stock != Entity.Null) return;
                stock = entity;
            }
            if (pieces == 3 && stock != Entity.Null)
            {
                EntityManager.AddComponent<Deleted>(stock);
                Log($"SHOULDER_STOCK_FENCE_SUPPRESSED count={++m_PhysicalFenceMarks}");
            }
        }

        private void StartShoulderSurface()
        {
            VerifyFenceTerrain();
            CheckSavedFence();
            var prefabs = World.GetExistingSystemManaged<PrefabSystem>();
            Require(prefabs.TryGetPrefab(new PrefabID(nameof(SurfacePrefab), PhysicalSurfacePrefab), out var asset) &&
                asset is SurfacePrefab, "The native landfill surface prefab is unavailable.");
            m_ShoulderPrefab = prefabs.GetEntity(asset);
            var rim = m_PhysicalRecord.Rim;
            var along = math.normalize(m_PhysicalRecord.FenceEnd - m_PhysicalRecord.FenceStart);
            var outward = m_PhysicalRecord.Outward;
            // Overlap only the inner seam. The outside edge stays inside the rerouted fence.
            m_ShoulderRing = new[] { rim - 4f * along - TrialOverlap * outward, rim + 4f * along - TrialOverlap * outward,
                rim + 4f * along + .55f * outward, rim + 2f * along + 2.1f * outward, rim + 2.55f * outward,
                rim - 2f * along + 2.1f * outward, rim - 4f * along + .55f * outward };
            var nodes = EntityManager.GetBuffer<Node>(m_WasteArea, true);
            var triangles = EntityManager.GetBuffer<Triangle>(m_WasteArea, true);
            for (int index = 0; index < m_ShoulderRing.Length; index++)
                Require(AreaUtils.IntersectArea(AtPhysicalPoint(m_ShoulderRing[index]), .02f, nodes, triangles) == (index < 2),
                    "The shoulder footprint did not match the planned overlap.");

            m_ShoulderTools = World.GetExistingSystemManaged<ToolSystem>();
            m_ShoulderTools.selected = Entity.Null;
            var camera = World.GetExistingSystemManaged<CameraUpdateSystem>().gamePlayController;
            if (camera != null)
            {
                camera.pivot = new Vector3(rim.x, 126f, rim.y);
                camera.rotation = new Vector3(66f, 155f, 0f);
                camera.zoom = 29f;
            }
            using var matches = GetEntityQuery(ComponentType.ReadOnly<Surface>(), ComponentType.ReadOnly<PrefabRef>(),
                ComponentType.Exclude<Temp>(), ComponentType.Exclude<Deleted>()).ToEntityArray(Allocator.Temp);
            var existing = matches.ToArray().Where(IsShoulderSurface).ToArray();
            Require(existing.Length == (m_ShoulderReload ? 1 : 0), "Expected a single saved surface only on reload.");
            if (m_ShoulderReload)
            {
                m_ShoulderEntity = existing[0];
                BeginShoulderReview();
                return;
            }
            Require(m_ShoulderTools.activeTool is DefaultToolSystem, "Another tool is active.");
            m_ShoulderTool = World.GetOrCreateSystemManaged<LandfillSurfaceTool>();
            m_ShoulderTools.activeTool = m_ShoulderTool;
            m_CheckFrame = UTime.frameCount + 5;
            m_Step = Step.ShoulderEmit;
        }

        private bool IsShoulderSurface(Entity entity)
        {
            if (!EntityManager.HasComponent<Surface>(entity) || !EntityManager.HasComponent<PrefabRef>(entity) ||
                EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab != m_ShoulderPrefab ||
                EntityManager.HasComponent<Owner>(entity) || EntityManager.HasComponent<Storage>(entity) ||
                !EntityManager.HasComponent<SurfaceLayerData>(entity) ||
                EntityManager.GetComponentData<SurfaceLayerData>(entity).m_Layer != m_ShoulderLayer ||
                !EntityManager.HasBuffer<Node>(entity)) return false;
            var ring = EntityManager.GetBuffer<Node>(entity, true);
            if (ring.Length != m_ShoulderRing.Length) return false;
            foreach (var target in m_ShoulderRing)
            {
                bool matched = false;
                foreach (var node in ring) matched |= math.distancesq(node.m_Position.xz, target) < .0004f;
                if (!matched) return false;
            }
            return true;
        }

        private void CheckShoulderTool(bool emitting)
        {
            Require(m_Simulation.selectedSpeed == 0f && m_ShoulderTools.activeTool == m_ShoulderTool,
                "The isolated surface tool was interrupted.");
            if (m_TimedButton || m_CornerFinishPreview)
            {
                Require(World.GetExistingSystemManaged<LandfillSurfacePrototype>()
                    .NoCompetingTimedDefinitions(emitting ? Entity.Null : m_ShoulderDefinition, allowActiveSelections: false) &&
                    (emitting || EntityManager.HasComponent<CreationDefinition>(m_ShoulderDefinition)),
                    "Another active edit competes with the approved surface placement.");
                return;
            }
            using var definitions = GetEntityQuery(ComponentType.ReadOnly<CreationDefinition>(),
                ComponentType.Exclude<Deleted>()).ToEntityArray(Allocator.Temp);
            Require(definitions.Length == (emitting ? 0 : 1) &&
                (emitting || definitions[0] == m_ShoulderDefinition), "Another creation definition is pending.");
        }

        private void EmitShoulderSurface()
        {
            if ((m_TimedButton || m_CornerFinishPreview) && !TimedSurfaceToolReady()) return;
            CheckShoulderTool(emitting: true);
            Require(GetEntityQuery(ComponentType.ReadOnly<Temp>(), ComponentType.Exclude<Deleted>()).IsEmptyIgnoreFilter,
                "Another preview is pending.");
            var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
            m_ShoulderDefinition = EntityManager.CreateEntity();
            EntityManager.AddComponentData(m_ShoulderDefinition, new CreationDefinition { m_Prefab = m_ShoulderPrefab });
            EntityManager.AddComponentData(m_ShoulderDefinition, new SurfaceLayerData(m_ShoulderLayer));
            var ring = EntityManager.AddBuffer<Node>(m_ShoulderDefinition);
            foreach (var v in m_ShoulderRing)
            {
                var p = AtPhysicalPoint(v);
                p.y = TerrainUtils.SampleHeight(ref terrain, p);
                Require(math.all(math.isfinite(p)), "The native surface needs valid terrain heights.");
                ring.Add(new Node(p, float.MinValue));
            }
            ring.Add(ring[0]);
            EntityManager.AddComponent<Updated>(m_ShoulderDefinition);
            m_CheckFrame = UTime.frameCount + 12;
            m_Deadline = DateTime.UtcNow.AddSeconds(12);
            m_Step = Step.ShoulderPreview;
        }

        private void VerifyShoulderPreview()
        {
            CheckShoulderTool(emitting: false);
            Require(DateTime.UtcNow < m_Deadline, "Native surface preview did not settle.");
            using var candidates = GetEntityQuery(ComponentType.ReadOnly<Temp>(),
                ComponentType.Exclude<Deleted>()).ToEntityArray(Allocator.Temp);
            if (candidates.Length == 0) return;
            Require(candidates.Length == 1 && IsShoulderSurface(candidates[0]), "Unexpected native preview or surface geometry.");
            var temp = EntityManager.GetComponentData<Temp>(candidates[0]);
            Require(temp.m_Original == Entity.Null && (temp.m_Flags & TempFlags.Create) != 0, "Expected a new native surface.");
            using var verdicts = GetEntityQuery(new EntityQueryDesc {
                Any = new[] { ComponentType.ReadOnly<Error>(), ComponentType.ReadOnly<Warning>(), ComponentType.ReadOnly<Override>() },
                None = new[] { ComponentType.ReadOnly<Deleted>() }
            }).ToEntityArray(Allocator.Temp);
            Require(verdicts.Length == 0 && m_ShoulderTool.NativeAllowApply, "Native surface placement refused or reported a conflict.");
            if (m_CornerFinishPreview && !m_CornerFinishCommit)
            {
                Log($"CORNER_NATIVE_SURFACE_PREVIEW nodes={m_ShoulderRing.Length} triangles={EntityManager.GetBuffer<Triangle>(candidates[0], true).Length}");
                ClearCornerFinishPreview();
                m_CheckFrame = UTime.frameCount + 12;
                m_Deadline = DateTime.UtcNow.AddSeconds(12);
                m_Step = Step.CornerPreviewClearing;
                return;
            }
            m_ShoulderEntity = candidates[0];
            m_ShoulderTool.Next = ApplyMode.Apply;
            m_CheckFrame = UTime.frameCount + 5;
            m_Step = Step.ShoulderCommit;
        }

        private void VerifyShoulderCommit()
        {
            Require(EntityManager.Exists(m_ShoulderEntity) && !EntityManager.HasComponent<Temp>(m_ShoulderEntity),
                "The native surface did not commit.");
            if (EntityManager.Exists(m_ShoulderDefinition) && !EntityManager.HasComponent<Deleted>(m_ShoulderDefinition))
                EntityManager.AddComponent<Deleted>(m_ShoulderDefinition);
            m_ShoulderTools.activeTool = World.GetExistingSystemManaged<DefaultToolSystem>();
            if (m_CornerFinishCommit && m_ApprovedCornerFinish)
            {
                AdvanceMultiEdgeStage(TimedPreparationStage.Surfaces);
                return;
            }
            if (m_CornerFinishCommit) CompleteCornerPlacement();
            else if (m_TimedTrial) CompleteTimedSurface();
            else BeginShoulderReview();
        }

        private void BeginShoulderReview()
        {
            Require(IsShoulderSurface(m_ShoulderEntity) && !EntityManager.HasComponent<Deleted>(m_ShoulderEntity) &&
                !EntityManager.HasComponent<Hidden>(m_ShoulderEntity) &&
                (EntityManager.GetComponentData<Area>(m_ShoulderEntity).m_Flags & AreaFlags.Complete) != 0,
                "The native surface is missing, incomplete, or hidden.");
            var geometry = EntityManager.GetComponentData<Geometry>(m_ShoulderEntity);
            Require(geometry.m_SurfaceArea > (m_ShoulderCompare ? 31f : 20f) &&
                geometry.m_SurfaceArea < (m_ShoulderCompare ? 41f : 31f) &&
                EntityManager.GetBuffer<Triangle>(m_ShoulderEntity, true).Length > 0, "Unexpected native surface size.");
            VerifyFenceTerrain();
            CheckSavedFence();
            Log($"SHOULDER_VERIFIED reload={m_ShoulderReload} prefab={PhysicalSurfacePrefab} layer={m_ShoulderLayer} overlapM={TrialOverlap:F2} areaM2={geometry.m_SurfaceArea:F2} fenceExact=True terrainExact=True");
            if (!m_ShoulderReload)
            {
                SaveCopy();
                return;
            }
            m_Deadline = DateTime.UtcNow.AddSeconds(100);
            m_Step = Step.ShoulderReview;
        }

        private void SaveBelowComparison()
        {
            Require(IsShoulderSurface(m_ShoulderEntity) && !EntityManager.HasComponent<Deleted>(m_ShoulderEntity),
                "The saved Above surface is missing before making the Below copy.");
            m_ShoulderLayer = SurfaceLayer.Below;
            EntityManager.SetComponentData(m_ShoulderEntity, new SurfaceLayerData(m_ShoulderLayer));
            if (!EntityManager.HasComponent<Updated>(m_ShoulderEntity)) EntityManager.AddComponent<Updated>(m_ShoulderEntity);
            m_CheckFrame = UTime.frameCount + 45;
            m_Step = Step.ShoulderCompareSave;
        }

        private void ReviewShoulderSurface()
        {
            double remaining = (m_Deadline - DateTime.UtcNow).TotalSeconds;
            if (remaining > 0)
            {
                if (m_ShoulderEarlyFenceGuard) CheckShoulderHover();
                if (!m_ShoulderLiveStarted && remaining < 72)
                {
                    m_ShoulderLiveStarted = true;
                    if (!EntityManager.HasComponent<Updated>(m_WasteArea)) EntityManager.AddComponent<Updated>(m_WasteArea);
                    m_Simulation.selectedSpeed = 1f;
                    Log($"SHOULDER_LIVE_CHECK started={m_ShoulderLiveStarted} ownerRefresh=True");
                }
                if (m_ShoulderLiveStarted && !m_ShoulderLiveFinished && remaining < 64)
                {
                    m_ShoulderLiveFinished = true;
                    m_Simulation.selectedSpeed = 0f;
                }
                var camera = World.GetExistingSystemManaged<CameraUpdateSystem>().gamePlayController;
                if (!m_ShoulderEarlyFenceGuard && camera != null && remaining < 75 && remaining > 35)
                {
                    float fraction = (float)((75 - remaining) / 40);
                    camera.rotation = new Vector3(math.lerp(66f, 53f, fraction), math.lerp(155f, 204f, fraction), 0f);
                }
                return;
            }
            VerifyFenceTerrain();
            CheckSavedFence(allowWasteChange: true, observeStockRegeneration: m_ShoulderCompare && !m_ShoulderEarlyFenceGuard);
            Require(IsShoulderSurface(m_ShoulderEntity) && !EntityManager.HasComponent<Deleted>(m_ShoulderEntity),
                "The native surface disappeared during review.");
            int stockPresent = 0;
            foreach (var lane in EntityManager.GetBuffer<Game.Net.SubLane>(m_WasteArea, true))
                if (TryPhysicalFence(lane.m_SubLane, out var curve) && IsPhysicalTarget(curve)) stockPresent++;
            Log($"SHOULDER_LIVE_CHECK finished={m_ShoulderLiveFinished} layer={m_ShoulderLayer} stockPresent={stockPresent} stockClears={m_PhysicalFenceMarks} fenceExact=True terrainExact=True");
            if (m_ShoulderEarlyFenceGuard)
            {
                using var liveAreaLanes = GetEntityQuery(ComponentType.ReadOnly<AreaLane>(),
                    ComponentType.ReadOnly<Game.Net.SecondaryLane>(), ComponentType.Exclude<Temp>(),
                    ComponentType.Exclude<Deleted>()).ToEntityArray(Allocator.Temp);
                Require(m_ShoulderLiveFinished && m_PhysicalFenceMarks > 0 &&
                    !liveAreaLanes.ToArray().Any(lane => TryPhysicalFence(lane, out var curve) && IsPhysicalTarget(curve)),
                    "The early guard did not intercept regeneration or the straight lane still exists.");
                Log($"SHOULDER_FENCE_GUARD_VERIFIED stockAbsent=True curvedPieces=3 accessAndCutsExact=True terrainExact=True");
                Require(m_ShoulderHoverCycles > 0, "No complete hover and clear cycle verified.");
                Log($"SHOULDER_HOVER_VERIFIED cycles={m_ShoulderHoverCycles}");
            }
            Finish("SHOULDER_RELOAD_COMPLETE");
        }

        private void CheckShoulderHover()
        {
            var raycast = World.GetExistingSystemManaged<ToolRaycastSystem>();
            bool hovering = raycast.GetRaycastResult(out var result) &&
                (result.m_Owner == m_WasteArea || result.m_Owner == m_Facility);
            int hidden = 0;
            foreach (var reference in EntityManager.GetBuffer<SubLane>(m_WasteArea, true))
            {
                Entity lane = reference.m_SubLane;
                if (EntityManager.HasComponent<LandfillFenceTrialPiece>(lane) && EntityManager.HasComponent<Hidden>(lane))
                    hidden++;
            }
            int previewPieces = CountVisibleShoulderPreviewPieces();
            if (hovering && hidden == 3 && previewPieces == 3 && m_PhysicalFenceMarks > 0)
                m_ShoulderHoverVisible = true;
            else if (m_ShoulderHoverVisible && !hovering && hidden == 0 && m_ShoulderPreviewOwner == Entity.Null)
            {
                m_ShoulderHoverVisible = false;
                m_ShoulderHoverCycles++;
            }
            int state = (hovering ? 16 : 0) + 4 * hidden + previewPieces;
            if (state == m_LastShoulderHoverState) return;
            m_LastShoulderHoverState = state;
            Log($"SHOULDER_HOVER landfill={hovering} hiddenReplacementPieces={hidden} visiblePreviewPieces={previewPieces} cycles={m_ShoulderHoverCycles}");
        }
    }

    public sealed partial class ShoulderFenceTrialGuard : Game.GameSystemBase
    {
        protected override void OnUpdate() =>
            World.GetExistingSystemManaged<LandfillPreparationTrial>()?.HoldShoulderFence();
    }

    public sealed partial class ShoulderStockFenceBirthGuard : Game.GameSystemBase
    {
        private EntityQuery m_NewAreaLanes;
        private EntityQuery m_NewPreviewLanes;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_NewAreaLanes = GetEntityQuery(ComponentType.ReadOnly<Created>(), ComponentType.ReadOnly<AreaLane>(),
                ComponentType.ReadOnly<Game.Net.SecondaryLane>(), ComponentType.Exclude<Temp>(),
                ComponentType.Exclude<Deleted>());
            m_NewPreviewLanes = GetEntityQuery(ComponentType.ReadOnly<Created>(), ComponentType.ReadOnly<AreaLane>(),
                ComponentType.ReadOnly<Game.Net.SecondaryLane>(), ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Owner>(),
                ComponentType.Exclude<Deleted>());
        }

        protected override void OnUpdate()
        {
            var trial = World.GetExistingSystemManaged<LandfillPreparationTrial>();
            trial?.BlockNewShoulderStockFence(m_NewAreaLanes);
            trial?.ReplaceShoulderHoverFence(m_NewPreviewLanes);
            trial?.GuardTimedFences(m_NewAreaLanes, m_NewPreviewLanes);
        }
    }
}
#endif
