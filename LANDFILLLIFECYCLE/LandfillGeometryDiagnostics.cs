using System;
using System.Collections.Generic;
using System.Globalization;
using Game.Areas;
using Game.Buildings;
using Game.Common;
using Game.Prefabs;
using Game.Tools;
using Unity.Entities;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    /// <summary>
    /// V5.8 diagnostic foundation. Reads only; no ECS writes, terrain sampling,
    /// surface emission, prefab changes, persistence or operational suppression.
    /// Raw subarea rings are observations, never approved build geometry.
    /// </summary>
    public static class LandfillGeometryDiagnostics
    {
        private const int MaxAreas = 128;
        private const int MaxNodes = 2048;
        private static string F(double value) => value.ToString("R", CultureInfo.InvariantCulture);
        private static string V(float3 p) => F(p.x) + "," + F(p.y) + "," + F(p.z);
        private static string E(Entity e) => e.Index + ":" + e.Version;

        private static bool Live(EntityManager em, Entity e)
        {
            return e != Entity.Null && em.Exists(e) &&
                !em.HasComponent<Deleted>(e) && !em.HasComponent<Temp>(e);
        }

        // Invoked on selection change or an explicit Cap Test request, never every frame.
        // Entity index AND version are diagnostic identifiers, not cross-save identities.
        public static void LogSnapshot(EntityManager em, Entity facility)
        {
            try
            {
                if (!Live(em, facility) || !em.HasComponent<Building>(facility) ||
                    !em.HasComponent<Game.Buildings.GarbageFacility>(facility) ||
                    !em.HasComponent<PrefabRef>(facility)) return;
                Entity prefab = em.GetComponentData<PrefabRef>(facility).m_Prefab;
                if (!Live(em, prefab) || !em.HasComponent<GarbageFacilityData>(prefab)) return;
                var data = em.GetComponentData<GarbageFacilityData>(prefab);
                if (!data.m_LongTermStorage) return;
                var building = em.GetComponentData<Building>(facility);
                var garbage = em.GetComponentData<Game.Buildings.GarbageFacility>(facility);
                string phase = em.HasComponent<LandfillClosureState>(facility)
                    ? em.GetComponentData<LandfillClosureState>(facility).m_Phase.ToString() : "Operating";
                string position = em.HasComponent<Game.Objects.Transform>(facility)
                    ? V(em.GetComponentData<Game.Objects.Transform>(facility).m_Position) : "unavailable";
                Mod.log.Info("GEOMETRY BEGIN facility=" + E(facility) + " prefab=" + E(prefab) +
                    " phase=" + phase + " position=" + position + " flags=" + garbage.m_Flags +
                    " prefabGarbageCapacity=" + data.m_GarbageCapacity +
                    " roadEdge=" + E(building.m_RoadEdge) + " roadLive=" + Live(em, building.m_RoadEdge) +
                    " roadIsEdge=" + (Live(em, building.m_RoadEdge) && em.HasComponent<Game.Net.Edge>(building.m_RoadEdge)) +
                    " roadCurvePosition=" + F(building.m_CurvePosition) +
                    " note=PrefabCapacityIsNotEffectiveCapacity;RoadReferenceIsNotVerifiedAccess");

                if (!em.HasBuffer<Game.Areas.SubArea>(facility))
                {
                    Mod.log.Info("GEOMETRY END facility=" + E(facility) + " status=NoDirectSubAreaBuffer");
                    return;
                }
                // Copy entity references before inspecting other buffers; keep no live buffer in a cache.
                var source = em.GetBuffer<Game.Areas.SubArea>(facility, true);
                int total = source.Length;
                var areas = new Entity[Math.Min(total, MaxAreas)];
                for (int i = 0; i < areas.Length; i++) areas[i] = source[i].m_Area;
                var seen = new HashSet<Entity>();
                int observed = 0;
                int nodeBudget = 4096;
                foreach (Entity area in areas)
                {
                    if (!seen.Add(area))
                    {
                        Mod.log.Info("AREA duplicate=" + E(area));
                        continue;
                    }
                    if (!Live(em, area))
                    {
                        Mod.log.Info("AREA skippedNonLive=" + E(area));
                        continue;
                    }
                    observed++;
                    LogArea(em, facility, area, ref nodeBudget);
                }
                Mod.log.Info("GEOMETRY END facility=" + E(facility) + " directReferences=" + total +
                    " observed=" + observed + " truncated=" + (total > MaxAreas) +
                    " scope=DirectSubAreasOnly;NoUnionOrTotalStorageClaim");
            }
            catch (Exception ex)
            {
                // Failure is explicit; no fallback polygon or guessed capacity is manufactured.
                Mod.log.Warn("GEOMETRY INCOMPLETE facility=" + E(facility) + " error=" + ex.GetType().Name + ": " + ex.Message);
            }
        }

        private static void LogArea(EntityManager em, Entity facility, Entity area, ref int nodeBudget)
        {
            bool hasOwner = em.HasComponent<Owner>(area);
            Entity owner = hasOwner ? em.GetComponentData<Owner>(area).m_Owner : Entity.Null;
            Entity prefab = em.HasComponent<PrefabRef>(area) ? em.GetComponentData<PrefabRef>(area).m_Prefab : Entity.Null;
            bool storagePrefab = Live(em, prefab) && em.HasComponent<StorageAreaData>(prefab);
            bool storageRuntime = em.HasComponent<Storage>(area);
            string storage = storageRuntime ? em.GetComponentData<Storage>(area).m_Amount.ToString(CultureInfo.InvariantCulture) : "unavailable";
            string resource = storagePrefab ? em.GetComponentData<StorageAreaData>(prefab).m_Resources.ToString() : "unavailable";
            string capacity = storagePrefab ? em.GetComponentData<StorageAreaData>(prefab).m_Capacity.ToString(CultureInfo.InvariantCulture) : "unavailable";
            Mod.log.Info("AREA entity=" + E(area) + " prefab=" + E(prefab) + " owner=" + E(owner) +
                " ownerStatus=" + (!hasOwner ? "Missing" : owner == facility ? "DirectMatch" : "OtherOwner") +
                " storageRuntime=" + storageRuntime + " storagePrefab=" + storagePrefab +
                " storageAmountRaw=" + storage + " resources=" + resource + " prefabAreaCapacityRaw=" + capacity);
            // A SubArea link is evidence of association, not proof that this is the garbage boundary.
            // Report mismatches without traversing/reparenting ownership or choosing a nearest polygon.
            if (!em.HasBuffer<Game.Areas.Node>(area))
            {
                Mod.log.Info("RING area=" + E(area) + " status=NoNodeBuffer");
                return;
            }
            var nodes = em.GetBuffer<Game.Areas.Node>(area, true);
            if (nodes.Length > MaxNodes || nodes.Length > nodeBudget)
            {
                Mod.log.Info("RING area=" + E(area) + " status=NodeLimitNotCaptured nodes=" + nodes.Length);
                return;
            }
            nodeBudget -= nodes.Length;
            var points = new float3[nodes.Length];
            bool finite = true;
            for (int i = 0; i < nodes.Length; i++)
            {
                points[i] = nodes[i].m_Position;
                finite &= math.all(math.isfinite(points[i]));
                Mod.log.Info("NODE area=" + E(area) + " index=" + i + " xyz=" + V(points[i]) +
                    " elevationRaw=" + F(nodes[i].m_Elevation));
            }
            int n = points.Length;
            bool closingDuplicate = n > 1 && math.all(points[0] == points[n - 1]);
            if (closingDuplicate) n--;
            if (!finite || n < 3)
            {
                Mod.log.Info("RING area=" + E(area) + " status=" + (!finite ? "NonFinite" : "TooFewNodes"));
                return;
            }
            // Translated double-precision shoelace avoids large world-coordinate cancellation.
            // This is algebraic projected area: self-intersection/holes/overlaps are NOT validated.
            double twiceArea = 0, perimeter = 0;
            float minY = points[0].y, maxY = minY;
            for (int i = 0; i < n; i++)
            {
                var a = points[i];
                var b = points[(i + 1) % n];
                double ax = (double)a.x - points[0].x, az = (double)a.z - points[0].z;
                double bx = (double)b.x - points[0].x, bz = (double)b.z - points[0].z;
                twiceArea += ax * bz - bx * az;
                double dx = (double)b.x - a.x, dz = (double)b.z - a.z;
                perimeter += Math.Sqrt(dx * dx + dz * dz);
                minY = Math.Min(minY, a.y);
                maxY = Math.Max(maxY, a.y);
            }
            Mod.log.Info("RING area=" + E(area) + " rawNodes=" + points.Length + " metricNodes=" + n +
                " closingDuplicate=" + closingDuplicate + " signedAlgebraicAreaXZ=" + F(twiceArea / 2) +
                " perimeterXZ=" + F(perimeter) + " nodeMinY=" + F(minY) + " nodeMaxY=" + F(maxY) +
                " status=ObservedOnly;TopologyUnvalidated;NotTerrainSamples;NotEmissionReady");
        }
    }
}


