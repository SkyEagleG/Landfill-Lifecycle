using System;
using System.Collections.Generic;
using Colossal.Serialization.Entities;
using Game.Common;
using Game.Prefabs;
using Unity.Entities;
using LotObjects = Game.Objects.SubObject;
using PrefabObjects = Game.Prefabs.SubObject;

namespace LANDFILLLIFECYCLE
{
    public struct LandfillCappingPropChoice : IComponentData, ISerializable
    {
        internal bool RemovePlaceholders;

        public void Serialize<T>(T writer) where T : IWriter => writer.Write(RemovePlaceholders);
        public void Deserialize<T>(T reader) where T : IReader => reader.Read(out RemovePlaceholders);
    }

    [InternalBufferCapacity(4)]
    public struct LandfillApprovedWastePrefab : IBufferElementData, ISerializable
    {
        internal Entity Prefab;

        public void Serialize<T>(T writer) where T : IWriter => writer.Write(Prefab);
        public void Deserialize<T>(T reader) where T : IReader => reader.Read(out Prefab);
    }

    internal sealed class LandfillPropReview
    {
        internal int MissingCount, ModdedCount;
        internal readonly HashSet<Entity> ModdedPrefabs = new HashSet<Entity>();
        internal bool HasCandidates => MissingCount != 0 || ModdedCount != 0;
    }

    public partial class LandfillWastePropSystem
    {
        private const int ReviewChildLimit = 4096;
        private const int ReviewPrefabLimit = 1024;

        internal LandfillPropReview ReviewCappingProps(Entity facility, Entity lot, bool includeMissing)
        {
            var review = new LandfillPropReview();
            if (!InGame || !ResolveLotOwner(lot, out Entity owner) || owner != facility ||
                !EM.HasBuffer<LotObjects>(lot)) return review;

            var modded = ReadVerifiedModdedWastePrefabs(lot);
            var missing = new MissingLandfillPropSweep(EM, m_Prefabs);
            var children = EM.GetBuffer<LotObjects>(lot, true);
            var seen = new HashSet<Entity>();
            for (int index = 0; index < Math.Min(children.Length, ReviewChildLimit); index++)
            {
                Entity child = children[index].m_SubObject;
                if (!seen.Add(child) || !MissingLandfillPropSweep.IsUnattachedStaticChild(EM, child, lot)) continue;
                Entity prefab = EM.GetComponentData<PrefabRef>(child).m_Prefab;
                if (modded.Contains(prefab))
                {
                    review.ModdedCount++;
                    review.ModdedPrefabs.Add(prefab);
                }
                else if (includeMissing && missing.IsCandidate(child, lot)) review.MissingCount++;
            }
            return review;
        }

        private HashSet<Entity> ReadVerifiedModdedWastePrefabs(Entity lot)
        {
            var random = new HashSet<Entity>();
            var excluded = new HashSet<Entity>();
            if (!TryGetPrefab(lot, out Entity lotPrefab) || !EM.HasBuffer<PrefabObjects>(lotPrefab))
                return random;

            // Only candidates from the lot's random spawn pool qualify. Exclude prefabs also used
            // at fixed positions, along its edge, or on its access lanes.
            const SubObjectFlags fixedPlacement = SubObjectFlags.EdgePlacement | SubObjectFlags.FixedPlacement |
                SubObjectFlags.CoursePlacement | SubObjectFlags.StartPlacement | SubObjectFlags.EndPlacement;
            int read = 0;
            foreach (var entry in EM.GetBuffer<PrefabObjects>(lotPrefab, true))
            {
                if (++read > ReviewPrefabLimit) return new HashSet<Entity>();
                if (!EM.HasBuffer<PlaceholderObjectElement>(entry.m_Prefab))
                {
                    excluded.Add(entry.m_Prefab);
                    continue;
                }
                bool dynamicPlacement = (entry.m_Flags & fixedPlacement) == 0;
                foreach (var choice in EM.GetBuffer<PlaceholderObjectElement>(entry.m_Prefab, true))
                {
                    if (++read > ReviewPrefabLimit) return new HashSet<Entity>();
                    Entity prefab = choice.m_Object;
                    if (!dynamicPlacement) excluded.Add(prefab);
                    else if (IsRegisteredPrefab(prefab) && m_Prefabs.TryGetPrefab<StaticObjectPrefab>(prefab, out var asset) &&
                        !asset.isBuiltin && EM.HasComponent<SpawnableObjectData>(prefab) &&
                        EM.GetComponentData<SpawnableObjectData>(prefab).m_Probability > 0) random.Add(prefab);
                }
            }
            random.ExceptWith(excluded);
            return random;
        }

        private bool IsApprovedCappingProp(Entity lot, Entity prefab)
        {
            if (!EM.HasComponent<Owner>(lot)) return false;
            Entity facility = EM.GetComponentData<Owner>(lot).m_Owner;
            if (!EM.HasBuffer<LandfillApprovedWastePrefab>(facility) || !IsCappingLot(facility, lot)) return false;
            foreach (var approved in EM.GetBuffer<LandfillApprovedWastePrefab>(facility, true))
                if (approved.Prefab == prefab) return true;
            return false;
        }
    }
}
