using System;
using System.Collections.Generic;
using Colossal.Serialization.Entities;
using Game;
using Game.Areas;
using Game.Buildings;
using Game.Common;
using Game.Economy;
using Game.Prefabs;
using Game.SceneFlow;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using ObjectSubObject = Game.Objects.SubObject;

namespace LANDFILLLIFECYCLE
{
    // Stored on the facility, with an entity reference to the exact lot cleared by capping.
    public struct LandfillWastePropSuppression : IComponentData, ISerializable
    {
        internal Entity Lot;

        public void Serialize<T>(T writer) where T : IWriter => writer.Write(Lot);
        public void Deserialize<T>(T reader) where T : IReader => reader.Read(out Lot);
    }

    public partial class LandfillWastePropSystem : GameSystemBase
    {
        private static readonly HashSet<string> VanillaWasteProps = new HashSet<string>(StringComparer.Ordinal)
        {
            "Trashpile01", "Trashpile02", "Trashpile03", "Trashpile04",
            "Trashpile05", "Trashpile06", "Trashpile07", "Trashpile08",
            "Trashbag01", "Trashbag02", "Trashbag03", "Trashbag04",
            "RubblePileConcrete01", "RubblePileConcrete02", "RubblePileConcrete03", "RubblePileConcrete04",
            "RubblePileMixed01", "RubblePileMixed02", "RubblePileMixed03", "RubblePileMixed04",
            "RubblePileWood01", "RubblePileWood02", "RubblePileWood03", "RubblePileWood04",
            "CardboardBox01", "CardboardBox02", "CardboardBox03",
            "Barrel01", "Barrel02", "Barrel03", "Crate01", "Crate02", "Crate03"
        };

        private EntityQuery m_RequestQuery;
        private PrefabSystem m_Prefabs;
        private EntityManager EM => EntityManager;

        internal bool InGame => GameManager.instance.gameMode == GameMode.Game && !GameManager.instance.isGameLoading;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Prefabs = World.GetOrCreateSystemManaged<PrefabSystem>();
            m_RequestQuery = GetEntityQuery(ComponentType.ReadOnly<CreationDefinition>(),
                ComponentType.ReadOnly<ObjectDefinition>(), ComponentType.ReadOnly<Updated>(),
                ComponentType.ReadOnly<Deleted>());
            RequireForUpdate(GetEntityQuery(new EntityQueryDesc { Any = new[]
            {
                ComponentType.ReadOnly<LandfillWastePropSuppression>(), ComponentType.ReadOnly<LandfillDevelopmentPropState>()
            } }));
        }

        private bool Live(Entity entity) => EM.Exists(entity) &&
            !EM.HasComponent<Temp>(entity) && !EM.HasComponent<Deleted>(entity) &&
            !EM.HasComponent<Destroyed>(entity);

        private bool ActiveCapping(Entity facility)
        {
            if (!Live(facility) || !EM.HasComponent<LandfillCappingPlan>(facility) ||
                !EM.HasComponent<LandfillClosureState>(facility)) return false;
            var state = EM.GetComponentData<LandfillClosureState>(facility);
            return state.m_Version == 1 && (state.m_Phase == LandfillLifecyclePhase.Capping ||
                state.m_Phase == LandfillLifecyclePhase.Closed);
        }

        private bool TryGetPrefab(Entity entity, out Entity prefab)
        {
            prefab = Entity.Null;
            if (!EM.HasComponent<PrefabRef>(entity)) return false;
            prefab = EM.GetComponentData<PrefabRef>(entity).m_Prefab;
            return IsRegisteredPrefab(prefab);
        }

        private bool IsRegisteredPrefab(Entity prefab) => EM.Exists(prefab) &&
            EM.HasComponent<PrefabData>(prefab) && EM.GetComponentData<PrefabData>(prefab).m_Index >= 0;

        private bool MatchesPrefab<T>(Entity prefab, string name) where T : PrefabBase =>
            m_Prefabs.TryGetPrefab<T>(prefab, out var asset) &&
            asset.GetPrefabID().Equals(new PrefabID(typeof(T).Name, name));

        private bool SupportedLot(Entity facility, Entity lot) =>
            EM.HasComponent<Game.Buildings.GarbageFacility>(facility) &&
            TryGetPrefab(facility, out Entity facilityPrefab) && MatchesPrefab<BuildingPrefab>(facilityPrefab, "Landfill01") &&
            EM.HasComponent<Storage>(lot) && EM.HasComponent<Game.Areas.Geometry>(lot) &&
            TryGetPrefab(lot, out Entity lotPrefab) && MatchesPrefab<LotPrefab>(lotPrefab, "Landfill Site Lot") &&
            EM.HasComponent<StorageAreaData>(lotPrefab) &&
            EM.GetComponentData<StorageAreaData>(lotPrefab).m_Resources == Resource.Garbage;

        internal bool IsSuppressedLot(Entity lot)
        {
            if (!ResolveLotOwner(lot, out Entity facility)) return false;
            if (TryGetDevelopmentState(facility, lot, out var state))
            {
                if (state.Basic == BasicPropMode.Remove) return true;
                if (state.Basic == BasicPropMode.Allow) return false;
            }
            return IsCappingLot(facility, lot);
        }

        private bool IsStockWasteProp(Entity prefab) =>
            IsRegisteredPrefab(prefab) &&
            m_Prefabs.TryGetPrefab<StaticObjectPrefab>(prefab, out var asset) &&
            VanillaWasteProps.Contains(asset.name) &&
            asset.GetPrefabID().Equals(new PrefabID(nameof(StaticObjectPrefab), asset.name));

        internal bool IsRemovableChild(Entity child, Entity lot) =>
            Live(child) && EM.HasComponent<Owner>(child) && EM.GetComponentData<Owner>(child).m_Owner == lot &&
            EM.HasComponent<Game.Objects.Static>(child) && EM.HasComponent<Game.Objects.Transform>(child) &&
            !EM.HasComponent<Game.Objects.Secondary>(child) && !EM.HasComponent<Game.Vehicles.Vehicle>(child) &&
            !EM.HasComponent<Game.Objects.Attached>(child) && !EM.HasComponent<Game.Objects.Attachment>(child) &&
            !EM.HasComponent<Building>(child) && !EM.HasComponent<Game.Net.Lane>(child) &&
            !EM.HasBuffer<ObjectSubObject>(child) && !EM.HasBuffer<Game.Net.SubLane>(child) &&
            !EM.HasBuffer<Game.Areas.SubArea>(child) && !EM.HasBuffer<Game.Net.SubNet>(child) &&
            TryGetPrefab(child, out Entity prefab) && IsStockWasteProp(prefab);

        internal void ClearForCommittedCover(Entity facility, Entity lot, LandfillPropReview review, bool removePlaceholders, bool removeModdedProps)
        {
            if (!InGame || !ActiveCapping(facility) || EM.HasComponent<LandfillWastePropSuppression>(facility) ||
                !Live(lot) || !EM.HasComponent<Owner>(lot) || EM.GetComponentData<Owner>(lot).m_Owner != facility ||
                !SupportedLot(facility, lot))
                return;

            var cover = EM.GetComponentData<LandfillCappingPlan>(facility).Cover;
            if (!Live(cover) || !EM.HasComponent<LandfillTestCover>(cover)) return;
            var tag = EM.GetComponentData<LandfillTestCover>(cover);
            if (tag.Version != 1 || tag.Facility != facility || tag.Source != lot) return;

            var targets = new HashSet<Entity>();
            HashSet<Entity> approved = null;
            if (removeModdedProps && review?.ModdedPrefabs.Count > 0)
            {
                approved = ReadVerifiedModdedWastePrefabs(lot);
                approved.IntersectWith(review.ModdedPrefabs);
            }
            bool removeStock = !TryGetDevelopmentState(facility, lot, out var state) || state.Basic != BasicPropMode.Allow;
            if (EM.HasBuffer<ObjectSubObject>(lot))
            {
                var children = EM.GetBuffer<ObjectSubObject>(lot, true);
                foreach (var item in children)
                {
                    Entity child = item.m_SubObject;
                    if ((removeStock && IsRemovableChild(child, lot)) ||
                        (approved?.Count > 0 && MissingLandfillPropSweep.IsUnattachedStaticChild(EM, child, lot) &&
                            approved.Contains(EM.GetComponentData<PrefabRef>(child).m_Prefab)))
                        targets.Add(child);
                }
            }

            // Add the save marker before playing back the native deletion marks so the spawn filter is already active.
            EM.AddComponentData(facility, new LandfillWastePropSuppression { Lot = lot });
            if (review?.HasCandidates == true)
                EM.AddComponentData(facility, new LandfillCappingPropChoice { RemovePlaceholders = removePlaceholders });
            if (approved?.Count > 0)
            {
                var buffer = EM.AddBuffer<LandfillApprovedWastePrefab>(facility);
                foreach (Entity prefab in approved) buffer.Add(new LandfillApprovedWastePrefab { Prefab = prefab });
            }
            foreach (Entity child in targets) EM.AddComponent<Deleted>(child);
            Mod.log.Info($"WASTE PROPS facility={facility} lot={lot} removed={targets.Count}");
            if (Mod.DetailedLoggingEnabled)
            {
                try
                {
                    new LandfillPropAudit(EM, m_Prefabs).Report(facility, lot, VanillaWasteProps,
                        line => Mod.log.Info($"{line}"));
                }
                catch (Exception error)
                {
                    Mod.log.Warn($"prop inventory failed for lot {lot}: {error.Message}");
                }
            }
        }

        protected override void OnUpdate()
        {
            if (!InGame || m_RequestQuery.IsEmptyIgnoreFilter) return;
            using var requests = m_RequestQuery.ToEntityArray(Allocator.Temp);
            foreach (Entity request in requests)
            {
                var definition = EM.GetComponentData<CreationDefinition>(request);
                if (definition.m_Flags != CreationFlags.Permanent || definition.m_Original != Entity.Null ||
                    definition.m_Attached != Entity.Null || definition.m_SubPrefab != Entity.Null ||
                    EM.HasComponent<PrefabRef>(request) || EM.HasComponent<Game.Objects.Object>(request) ||
                    EM.HasComponent<OwnerDefinition>(request) ||
                    (!(IsSuppressedLot(definition.m_Owner) && IsStockWasteProp(definition.m_Prefab)) &&
                        !IsApprovedCappingProp(definition.m_Owner, definition.m_Prefab))) continue;

                var placement = EM.GetComponentData<ObjectDefinition>(request);
                if (placement.m_ParentMesh != -1 || !placement.m_Position.Equals(placement.m_LocalPosition) ||
                    !placement.m_Rotation.Equals(placement.m_LocalRotation) ||
                    (EM.HasBuffer<Game.Prefabs.SubArea>(definition.m_Prefab) &&
                        EM.GetBuffer<Game.Prefabs.SubArea>(definition.m_Prefab, true).Length != 0) ||
                    (EM.HasBuffer<Game.Prefabs.SubNet>(definition.m_Prefab) &&
                        EM.GetBuffer<Game.Prefabs.SubNet>(definition.m_Prefab, true).Length != 0)) continue;

                // AreaSpawnSystem puts Deleted on these transient requests for its own cleanup.
                // GenerateObjectsSystem only consumes requests still carrying CreationDefinition.
                EM.RemoveComponent<CreationDefinition>(request);
            }
        }
    }

    public partial class LandfillWastePropRelocationGuard : GameSystemBase
    {
        private EntityQuery m_UpdatedLots;
        private readonly List<Entity> m_Deferred = new List<Entity>();
        private LandfillWastePropSystem m_WasteProps;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_WasteProps = World.GetOrCreateSystemManaged<LandfillWastePropSystem>();
            m_UpdatedLots = GetEntityQuery(ComponentType.ReadOnly<Storage>(),
                ComponentType.ReadOnly<Owner>(), ComponentType.ReadOnly<Updated>());
            RequireForUpdate(GetEntityQuery(new EntityQueryDesc { Any = new[]
            {
                ComponentType.ReadOnly<LandfillWastePropSuppression>(), ComponentType.ReadOnly<LandfillDevelopmentPropState>()
            } }));
        }

        protected override void OnUpdate()
        {
            if (!m_WasteProps.InGame || m_UpdatedLots.IsEmptyIgnoreFilter) return;
            using var updated = m_UpdatedLots.ToEntityArray(Allocator.Temp);
            foreach (Entity lot in updated)
            {
                if (!m_WasteProps.NeedsRelocationGuard(lot)) continue;

                // A refused native spawn can still mark the lot Updated. Skip native object
                // relocation for this lot so it cannot move or discard remaining placeholders.
                EntityManager.RemoveComponent<Updated>(lot);
                m_Deferred.Add(lot);
            }
        }

        internal void Restore()
        {
            foreach (Entity lot in m_Deferred)
                if (EntityManager.Exists(lot) && !EntityManager.HasComponent<Updated>(lot))
                    EntityManager.AddComponent<Updated>(lot);
            m_Deferred.Clear();
        }
    }

    public partial class LandfillWastePropRelocationRestore : GameSystemBase
    {
        private LandfillWastePropRelocationGuard m_Guard;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Guard = World.GetOrCreateSystemManaged<LandfillWastePropRelocationGuard>();
        }

        protected override void OnUpdate() => m_Guard.Restore();
    }
}
