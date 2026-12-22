using System;
using System.Reflection;
using Game;
using Game.Buildings;
using Game.Common;
using Game.Pathfind;
using Game.Simulation;
using Unity.Collections;
using Unity.Entities;
using GarbageFacility = Game.Buildings.GarbageFacility;

namespace LANDFILLLIFECYCLE
{
    public struct LandfillTransferExcluded : IComponentData { }

    // Stops new requests from entering the dispatcher action job. Requests and cargo
    // already owned by TripNeeded or a vehicle remain under vanilla control.
    public partial class LandfillTransferProtection : GameSystemBase
    {
        private static readonly FieldInfo RequestQueryField = typeof(GarbageTransferDispatchSystem)
            .GetField("m_RequestQuery", BindingFlags.Instance | BindingFlags.NonPublic);

        private const int DispatchInterval = 16;
        private const GarbageFacilityFlags AvailabilityFlags = GarbageFacilityFlags.HasAvailableGarbageTrucks |
            GarbageFacilityFlags.HasAvailableDeliveryTrucks | GarbageFacilityFlags.HasAvailableSpace;

        private GarbageTransferDispatchSystem m_Dispatcher;
        private EntityQuery m_OriginalQuery;
        private EntityQuery m_FilteredQuery;
        private EntityQuery m_ClosureSites;
        private EntityQuery m_FacilityDispatches;
        private bool m_Installed;
        private string m_LastFailure;

        public override int GetUpdateInterval(SystemUpdatePhase phase) => DispatchInterval;
        public override int GetUpdateOffset(SystemUpdatePhase phase) => -1;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Dispatcher = World.GetOrCreateSystemManaged<GarbageTransferDispatchSystem>();
            using var protectedSites = new EntityQueryBuilder(Allocator.Temp).WithAll<GarbageFacility>()
                .WithAny<LandfillClosureState, LandfillOutwardConstructionWork, LandfillPreGrade, LandfillRegradeWork>();
            m_ClosureSites = GetEntityQuery(protectedSites);
            m_FacilityDispatches = GetEntityQuery(
                ComponentType.ReadOnly<GarbageFacility>(), ComponentType.ReadOnly<ServiceDispatch>(),
                ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Game.Tools.Temp>());
        }

        internal bool QueryReady()
        {
            try
            {
                if (RequestQueryField?.FieldType != typeof(EntityQuery) ||
                    m_Dispatcher.GetUpdateInterval(SystemUpdatePhase.GameSimulation) != DispatchInterval ||
                    m_Dispatcher.GetUpdateOffset(SystemUpdatePhase.GameSimulation) != -1)
                    return Fail("Vanilla transfer scheduler differs from the expected shape.");

                var current = (EntityQuery)RequestQueryField.GetValue(m_Dispatcher);
                if (!EntityManager.IsQueryValid(current))
                    return Fail("Vanilla transfer request query is invalid.");
                if (m_Installed)
                    return current.Equals(m_FilteredQuery) || Fail("Vanilla transfer request query changed.");

                using var original = new EntityQueryBuilder(Allocator.Temp)
                    .WithAll<GarbageTransferRequest, UpdateFrame>();
                if (!current.CompareQuery(original))
                    return Fail("Vanilla transfer request query differs from the expected shape.");

                using var filtered = new EntityQueryBuilder(Allocator.Temp)
                    .WithAll<GarbageTransferRequest, UpdateFrame>().WithNone<LandfillTransferExcluded>();
                m_FilteredQuery = m_Dispatcher.GetEntityQuery(filtered);
                if (!EntityManager.IsQueryValid(m_FilteredQuery) || !m_FilteredQuery.CompareQuery(filtered))
                    return Fail("Could not verify the transfer exclusion query.");

                m_OriginalQuery = current;
                RequestQueryField.SetValue(m_Dispatcher, m_FilteredQuery);
                m_Installed = m_FilteredQuery.Equals((EntityQuery)RequestQueryField.GetValue(m_Dispatcher));
                if (!m_Installed) return Fail("Transfer query readback failed.");

                Mod.log.Info("transfer guard installed its dispatcher query.");
                return true;
            }
            catch (Exception error)
            {
                return Fail($"Transfer query setup failed: {error.Message}");
            }
        }

        protected override void OnUpdate()
        {
            if (!QueryReady())
                return;

            try
            {
                ClearAvailability();
                // Read the original query so marked requests can be restored after a reset.
                using var requests = m_OriginalQuery.ToEntityArray(Allocator.Temp);
                foreach (Entity entity in requests)
                {
                    bool block = ShouldBlock(entity);
                    bool marked = EntityManager.HasComponent<LandfillTransferExcluded>(entity);
                    if (block == marked) continue;
                    if (block)
                    {
                        EntityManager.AddComponent<LandfillTransferExcluded>(entity);
                        if (m_FilteredQuery.Matches(entity))
                            Fail($"Blocked transfer request {entity} still matches the dispatcher query.");
                        else
                            Mod.log.Info($"transfer cutoff excluded request={entity} before dispatcher");
                    }
                    else
                        EntityManager.RemoveComponent<LandfillTransferExcluded>(entity);
                }
            }
            catch (Exception error)
            {
                Fail($"Transfer request screening failed: {error.Message}");
            }
        }

        internal void BeforeFacilityTick()
        {
            try
            {
                ClearAvailability();
                if (m_ClosureSites.IsEmptyIgnoreFilter) return;
                using var facilities = m_FacilityDispatches.ToEntityArray(Allocator.Temp);
                foreach (Entity facility in facilities)
                {
                    var dispatches = EntityManager.GetBuffer<ServiceDispatch>(facility);
                    for (int i = dispatches.Length - 1; i >= 0; i--)
                    {
                        Entity request = dispatches[i].m_Request;
                        if (!EntityManager.HasComponent<GarbageTransferRequest>(request) ||
                            (!IsProtectedSite(facility) && !ShouldBlock(request)))
                            continue;

                        // The facility job consumes this entry when it tries to spawn a truck.
                        // Keep the request entity for any native trip already referencing it.
                        dispatches.RemoveAt(i);
                        Mod.log.Info($"transfer cutoff removed queued dispatch facility={facility} request={request} before facility tick");
                    }
                }
            }
            catch (Exception error)
            {
                Fail($"Facility dispatch screening failed: {error.Message}");
            }
        }

        private bool ShouldBlock(Entity request)
        {
            var transfer = EntityManager.GetComponentData<GarbageTransferRequest>(request);
            if (IsProtectedSite(transfer.m_Facility)) return true;
            if (EntityManager.HasComponent<PathInformation>(request))
            {
                var path = EntityManager.GetComponentData<PathInformation>(request);
                return IsProtectedSite(path.m_Origin) || IsProtectedSite(path.m_Destination);
            }
            return false;
        }

        private bool IsProtectedSite(Entity entity)
        {
            if (entity == Entity.Null || !EntityManager.HasComponent<GarbageFacility>(entity) ||
                EntityManager.HasComponent<Deleted>(entity))
                return false;
            if (EntityManager.HasComponent<LandfillOutwardConstructionWork>(entity) ||
                EntityManager.HasComponent<LandfillRegradeWork>(entity) ||
                LandfillClosureSystem.PreGradeHolding(EntityManager, entity)) return true;
            if (!EntityManager.HasComponent<LandfillClosureState>(entity)) return false;
            var phase = EntityManager.GetComponentData<LandfillClosureState>(entity).m_Phase;
            return phase == LandfillLifecyclePhase.Capping || phase == LandfillLifecyclePhase.Closed;
        }

        private void ClearAvailability()
        {
            using var sites = m_ClosureSites.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in sites)
            {
                if (!IsProtectedSite(entity)) continue;
                var facility = EntityManager.GetComponentData<GarbageFacility>(entity);
                if (facility.m_AcceptGarbagePriority == 0f && facility.m_DeliverGarbagePriority == 0f &&
                    (facility.m_Flags & AvailabilityFlags) == 0)
                    continue;
                facility.m_AcceptGarbagePriority = 0f;
                facility.m_DeliverGarbagePriority = 0f;
                facility.m_Flags &= ~AvailabilityFlags;
                EntityManager.SetComponentData(entity, facility);
            }
        }

        private bool Fail(string reason)
        {
            if (m_LastFailure != reason)
                Mod.log.Warn($"transfer protection unverified. {reason}");
            m_LastFailure = reason;
            return false;
        }

        protected override void OnDestroy()
        {
            if (m_Installed && EntityManager.IsQueryValid(m_OriginalQuery) &&
                m_FilteredQuery.Equals((EntityQuery)RequestQueryField.GetValue(m_Dispatcher)))
                RequestQueryField.SetValue(m_Dispatcher, m_OriginalQuery);
            base.OnDestroy();
        }
    }
}
