using System;
using System.Collections.Generic;
using System.Diagnostics;
using Game.Common;
using Game.Prefabs;
using Game.Tools;
using Game.Vehicles;
using Unity.Entities;
using LotObjects = Game.Objects.SubObject;
using PrefabObjects = Game.Prefabs.SubObject;

namespace LANDFILLLIFECYCLE
{
    internal sealed class LandfillPropAudit
    {
        private const int MaxOwnedObjects = 4096;
        private const int MaxVehicleLinks = 128;
        private const int MaxPoolLinks = 1024;
        private const int MaxReportedGroups = 64;
        private readonly EntityManager entities;
        private readonly PrefabSystem prefabs;

        internal LandfillPropAudit(EntityManager entities, PrefabSystem prefabs)
        {
            this.entities = entities;
            this.prefabs = prefabs;
        }

        internal void Report(Entity facility, Entity lot, ISet<string> reviewedWaste, Action<string> log)
        {
            long started = Stopwatch.GetTimestamp();
            var rows = new SortedDictionary<string, int>(StringComparer.Ordinal);
            var sources = new Dictionary<Entity, string>();
            var seen = new HashSet<Entity>();
            var pool = new HashSet<Entity>();
            int poolLinks = 0;
            bool poolLimitReached = false;
            if (entities.HasComponent<PrefabRef>(lot))
            {
                Entity lotPrefab = entities.GetComponentData<PrefabRef>(lot).m_Prefab;
                if (entities.HasBuffer<PrefabObjects>(lotPrefab))
                {
                    foreach (var entry in entities.GetBuffer<PrefabObjects>(lotPrefab, true))
                    {
                        if (poolLinks++ >= MaxPoolLinks)
                        {
                            poolLimitReached = true;
                            break;
                        }
                        if ((entry.m_Flags & SubObjectFlags.EdgePlacement) != 0)
                        {
                            Add(rows, "pool-edge " + Describe(entry.m_Prefab, sources));
                            continue;
                        }
                        if (!entities.HasBuffer<PlaceholderObjectElement>(entry.m_Prefab))
                        {
                            if (pool.Add(entry.m_Prefab))
                                RecordPoolPrefab(entry.m_Prefab, "pool-random", reviewedWaste, sources, rows);
                            continue;
                        }
                        foreach (var choice in entities.GetBuffer<PlaceholderObjectElement>(entry.m_Prefab, true))
                        {
                            if (poolLinks++ >= MaxPoolLinks)
                            {
                                poolLimitReached = true;
                                break;
                            }
                            Entity prefab = choice.m_Object;
                            if (!entities.HasComponent<SpawnableObjectData>(prefab) ||
                                entities.GetComponentData<SpawnableObjectData>(prefab).m_Probability <= 0 ||
                                !pool.Add(prefab)) continue;
                            string kind = entities.HasBuffer<ObjectRequirementElement>(prefab) ? "pool-conditional" : "pool-random";
                            RecordPoolPrefab(prefab, kind, reviewedWaste, sources, rows);
                        }
                        if (poolLimitReached) break;
                    }
                }
            }

            int unreadObjects = 0;
            if (entities.HasBuffer<LotObjects>(lot))
            {
                var objects = entities.GetBuffer<LotObjects>(lot, true);
                int count = Math.Min(objects.Length, MaxOwnedObjects);
                unreadObjects = objects.Length - count;
                for (int i = 0; i < count; i++)
                {
                    var item = objects[i];
                    if (entities.HasComponent<Owner>(item.m_SubObject) &&
                        entities.GetComponentData<Owner>(item.m_SubObject).m_Owner == lot)
                        Inspect(item.m_SubObject, seen, pool, sources, rows);
                }
            }

            int unreadVehicleLinks = InspectOwnedVehicles(facility, seen, pool, sources, rows) +
                InspectOwnedVehicles(lot, seen, pool, sources, rows);

            double milliseconds = (Stopwatch.GetTimestamp() - started) * 1000d / Stopwatch.Frequency;
            log(FormattableString.Invariant($"PROP_AUDIT lot={lot} directObjectsAndVehicleLinks={seen.Count} randomPoolPrefabs={pool.Count} poolLimitReached={poolLimitReached} unreadObjects={unreadObjects} unreadVehicleLinks={unreadVehicleLinks} auditMs={milliseconds:F3}"));
            int reported = 0;
            foreach (var row in rows)
            {
                if (reported++ >= MaxReportedGroups) break;
                log($"PROP_AUDIT {row.Key} count={row.Value}");
            }
            if (rows.Count > MaxReportedGroups) log($"PROP_AUDIT omittedGroups={rows.Count - MaxReportedGroups}");
        }

        private void RecordPoolPrefab(Entity prefab, string kind, ISet<string> reviewedWaste,
            Dictionary<Entity, string> sources, SortedDictionary<string, int> rows)
        {
            if (entities.HasComponent<PrefabData>(prefab) && entities.GetComponentData<PrefabData>(prefab).m_Index >= 0 &&
                prefabs.TryGetPrefab<StaticObjectPrefab>(prefab, out var asset) && asset.isBuiltin &&
                reviewedWaste.Contains(asset.name) && asset.GetPrefabID().Equals(new PrefabID(nameof(StaticObjectPrefab), asset.name)))
                return;
            Add(rows, kind + " outside-reviewed-waste " + Describe(prefab, sources));
        }

        private int InspectOwnedVehicles(Entity owner, HashSet<Entity> seen, HashSet<Entity> pool,
            Dictionary<Entity, string> sources, SortedDictionary<string, int> rows)
        {
            if (!entities.HasBuffer<OwnedVehicle>(owner)) return 0;
            var vehicles = entities.GetBuffer<OwnedVehicle>(owner, true);
            int count = Math.Min(vehicles.Length, MaxVehicleLinks);
            for (int i = 0; i < count; i++)
            {
                Entity entity = vehicles[i].m_Vehicle;
                if (!entities.HasComponent<Vehicle>(entity) || !entities.HasComponent<Owner>(entity) ||
                    entities.GetComponentData<Owner>(entity).m_Owner != owner) continue;
                Inspect(entity, seen, pool, sources, rows);
            }
            return vehicles.Length - count;
        }

        private void Inspect(Entity entity, HashSet<Entity> seen, HashSet<Entity> pool,
            Dictionary<Entity, string> sources, SortedDictionary<string, int> rows)
        {
            if (!entities.Exists(entity) || entities.HasComponent<Deleted>(entity) ||
                entities.HasComponent<Temp>(entity) || !seen.Add(entity)) return;
            Entity prefab = entities.HasComponent<PrefabRef>(entity)
                ? entities.GetComponentData<PrefabRef>(entity).m_Prefab : Entity.Null;
            string kind = entities.HasComponent<Vehicle>(entity) ? "actual-vehicle " :
                entities.HasComponent<Game.Objects.Static>(entity) ? (pool.Contains(prefab) ? "pool-owned " : "other-owned-static ") :
                "other-owned ";
            Add(rows, kind + Describe(prefab, sources));
        }

        private string Describe(Entity entity, Dictionary<Entity, string> sources)
        {
            if (sources.TryGetValue(entity, out var description)) return description;
            if (!entities.HasComponent<PrefabData>(entity)) description = "unresolved";
            else
            {
                var data = entities.GetComponentData<PrefabData>(entity);
                if (data.m_Index < 0)
                {
                    try { description = "obsolete " + prefabs.GetObsoleteID(entity); }
                    catch (ArgumentOutOfRangeException) { description = "unresolved obsolete index"; }
                }
                else if (prefabs.TryGetPrefab(entity, out PrefabBase asset)) description = Describe(asset);
                else description = "unresolved registered prefab";
            }
            sources.Add(entity, description);
            return description;
        }

        internal static string Describe(PrefabBase asset)
        {
            string origin = asset.isBuiltin ? "builtin" :
                asset.isSubscribedMod ? "subscribed-mod" :
                asset.asset != null ? "other-asset" : "origin-unknown";
            return $"{origin} {asset.GetPrefabID()}";
        }

        private static void Add(SortedDictionary<string, int> counts, string key)
        {
            counts.TryGetValue(key, out int count);
            counts[key] = count + 1;
        }
    }
}
