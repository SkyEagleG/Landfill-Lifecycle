using System;
using System.Collections.Generic;
using Colossal.Serialization.Entities;
using Game;
using Game.Common;
using Game.Prefabs;
using Game.Rendering;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using LotObjects = Game.Objects.SubObject;

namespace LANDFILLLIFECYCLE
{
    public partial class LandfillPlaceholderCleanupSystem : GameSystemBase
    {
        private const uint SweepInterval = 16;
        private const uint IdleInterval = 256;
        private EntityQuery m_CappedSites;
        private EntityQuery m_ExplicitSites;
        private SimulationSystem m_Simulation;
        private LandfillWastePropSystem m_WasteProps;
        private MissingLandfillPropSweep m_Sweep;
        private Entity m_Lot;
        private int m_NextSite, m_NextChild, m_MarkedInPass;
        private uint m_LastSweepFrame;
        private uint m_Interval;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_CappedSites = GetEntityQuery(new EntityQueryDesc { Any = new[]
            {
                ComponentType.ReadOnly<LandfillWastePropSuppression>(), ComponentType.ReadOnly<LandfillDevelopmentPropState>()
            } });
            m_ExplicitSites = GetEntityQuery(new EntityQueryDesc { Any = new[]
            {
                ComponentType.ReadOnly<LandfillDevelopmentPropState>(), ComponentType.ReadOnly<LandfillCappingPropChoice>()
            } });
            RequireForUpdate(m_CappedSites);
            m_Simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            m_WasteProps = World.GetOrCreateSystemManaged<LandfillWastePropSystem>();
            m_Sweep = new MissingLandfillPropSweep(EntityManager, World.GetOrCreateSystemManaged<PrefabSystem>());
        }

        protected override void OnGameLoaded(Context context)
        {
            ResetPass();
            m_NextSite = 0;
            m_Interval = 0;
        }

        protected override void OnUpdate()
        {
            bool autoCleanup = Mod.CurrentSettings?.RemoveMissingLandfillPlaceholders == true;
            if (!autoCleanup && m_ExplicitSites.IsEmptyIgnoreFilter)
            {
                ResetPass();
                m_Interval = 0;
                return;
            }
            if (!m_WasteProps.InGame || m_Simulation.selectedSpeed <= 0f) return;

            uint frame = m_Simulation.frameIndex;
            if (m_Interval != 0 && frame - m_LastSweepFrame < m_Interval) return;
            m_LastSweepFrame = frame;
            if (!m_WasteProps.GetSweepModes(m_Lot, autoCleanup, out bool removeBasic, out PlaceholderMode placeholders))
            {
                ResetPass();
                m_Lot = FindNextLot(autoCleanup);
                if (!m_WasteProps.GetSweepModes(m_Lot, autoCleanup, out removeBasic, out placeholders))
                {
                    m_Interval = IdleInterval;
                    return;
                }
            }

            // Only one bounded batch across the city per update. Continue the current lot
            // before rotating to the next one, and slow down after a pass with no work.
            m_MarkedInPass += m_Sweep.Run(m_Lot, ref m_NextChild, m_WasteProps, removeBasic, placeholders);
            m_Interval = SweepInterval;
            if (m_NextChild != 0) return;

            if (m_MarkedInPass == 0) m_Interval = IdleInterval;
            else if (Mod.DetailedLoggingEnabled)
                Mod.log.Info($"PROP CLEANUP lot={m_Lot} changes={m_MarkedInPass} basic={removeBasic} placeholders={placeholders}");
            ResetPass();
        }

        private Entity FindNextLot(bool autoCleanup)
        {
            using var facilities = m_CappedSites.ToEntityArray(Allocator.Temp);
            for (int checkedSites = 0; checkedSites < facilities.Length; checkedSites++)
            {
                if (m_NextSite >= facilities.Length) m_NextSite = 0;
                Entity site = facilities[m_NextSite++];
                Entity lot = m_WasteProps.ManagedLot(site);
                if (m_WasteProps.GetSweepModes(lot, autoCleanup, out _, out _)) return lot;
            }
            return Entity.Null;
        }

        private void ResetPass()
        {
            m_Lot = Entity.Null;
            m_NextChild = 0;
            m_MarkedInPass = 0;
        }
    }

    internal sealed class MissingLandfillPropSweep
    {
        private enum Work { Delete, Hide, Show }
        private const int MaxInspected = 256;
        private const int MaxMarked = 32;
        private readonly EntityManager m_Entities;
        private readonly PrefabSystem m_Prefabs;
        private readonly List<(Entity Entity, Work Kind)> m_Targets = new List<(Entity, Work)>(MaxMarked);
        private readonly Dictionary<Entity, bool> m_MissingStaticPrefabs = new Dictionary<Entity, bool>();

        internal MissingLandfillPropSweep(EntityManager entities, PrefabSystem prefabs)
        {
            m_Entities = entities;
            m_Prefabs = prefabs;
        }

        internal int Run(Entity lot, ref int nextIndex, LandfillWastePropSystem waste, bool removeBasic, PlaceholderMode placeholders)
        {
            m_Targets.Clear();
            m_MissingStaticPrefabs.Clear();
            if (!m_Entities.HasBuffer<LotObjects>(lot))
            {
                nextIndex = 0;
                return 0;
            }

            var children = m_Entities.GetBuffer<LotObjects>(lot, true);
            int length = children.Length;
            if (nextIndex >= length) nextIndex = 0;
            int inspected = 0;
            while (inspected < MaxInspected && nextIndex < length && m_Targets.Count < MaxMarked)
            {
                Entity child = children[nextIndex++].m_SubObject;
                inspected++;
                if (removeBasic && waste.IsRemovableChild(child, lot))
                    AddTarget(child, Work.Delete);
                else if (placeholders == PlaceholderMode.Delete && IsCandidate(child, lot) &&
                    !m_Entities.HasComponent<LandfillHiddenPlaceholder>(child))
                    AddTarget(child, Work.Delete);
                else if (placeholders == PlaceholderMode.Hide && IsCandidate(child, lot) &&
                    !m_Entities.HasComponent<Hidden>(child))
                    AddTarget(child, Work.Hide);
                else if ((placeholders == PlaceholderMode.Show ||
                    (placeholders == PlaceholderMode.Hide && !IsCandidate(child, lot))) &&
                    m_Entities.HasComponent<LandfillHiddenPlaceholder>(child) &&
                    m_Entities.HasComponent<Owner>(child) && m_Entities.GetComponentData<Owner>(child).m_Owner == lot)
                    AddTarget(child, Work.Show);
            }
            if (nextIndex == length) nextIndex = 0;

            // The buffer view is finished before structural changes. Native deletion owns
            // render and reference cleanup, including removal from the lot's SubObject buffer.
            foreach (var target in m_Targets)
            {
                switch (target.Kind)
                {
                    case Work.Delete:
                        m_Entities.AddComponent<Deleted>(target.Entity);
                        break;
                    case Work.Hide:
                        m_Entities.AddComponent<Hidden>(target.Entity);
                        if (!m_Entities.HasComponent<LandfillHiddenPlaceholder>(target.Entity))
                            m_Entities.AddComponent<LandfillHiddenPlaceholder>(target.Entity);
                        MarkRenderUpdate(m_Entities, target.Entity);
                        break;
                    case Work.Show:
                        Restore(m_Entities, target.Entity);
                        break;
                }
            }
            return m_Targets.Count;
        }

        private void AddTarget(Entity child, Work kind)
        {
            foreach (var target in m_Targets)
                if (target.Entity == child) return;
            m_Targets.Add((child, kind));
        }

        internal static void Restore(EntityManager em, Entity child)
        {
            if (em.HasComponent<Hidden>(child)) em.RemoveComponent<Hidden>(child);
            em.RemoveComponent<LandfillHiddenPlaceholder>(child);
            MarkRenderUpdate(em, child);
        }

        private static void MarkRenderUpdate(EntityManager em, Entity child)
        {
            if (!em.HasComponent<BatchesUpdated>(child)) em.AddComponent<BatchesUpdated>(child);
        }

        internal bool IsCandidate(Entity child, Entity lot)
        {
            if (!IsUnattachedStaticChild(m_Entities, child, lot)) return false;

            Entity prefab = m_Entities.GetComponentData<PrefabRef>(child).m_Prefab;
            if (!m_MissingStaticPrefabs.TryGetValue(prefab, out bool missing))
            {
                missing = IsMissingStaticPrefab(prefab);
                m_MissingStaticPrefabs.Add(prefab, missing);
            }
            return missing;
        }

        internal static bool IsUnattachedStaticChild(EntityManager entities, Entity child, Entity lot) =>
            entities.Exists(child) && !entities.HasComponent<Deleted>(child) && !entities.HasComponent<Temp>(child) &&
            !entities.HasComponent<Destroyed>(child) && entities.HasComponent<Owner>(child) &&
            entities.GetComponentData<Owner>(child).m_Owner == lot && entities.HasComponent<PrefabRef>(child) &&
            entities.HasComponent<Game.Objects.Static>(child) && entities.HasComponent<Game.Objects.Transform>(child) &&
            !entities.HasComponent<Game.Objects.Secondary>(child) && !entities.HasComponent<Game.Objects.Attached>(child) &&
            !entities.HasComponent<Game.Objects.Attachment>(child) && !entities.HasComponent<Game.Vehicles.Vehicle>(child) &&
            !entities.HasComponent<Game.Buildings.Building>(child) && !entities.HasComponent<Game.Net.Lane>(child) &&
            !entities.HasComponent<Game.Net.Edge>(child) && !entities.HasBuffer<LotObjects>(child) &&
            !entities.HasBuffer<Game.Areas.SubArea>(child) && !entities.HasBuffer<Game.Net.SubNet>(child) &&
            !entities.HasBuffer<Game.Net.SubLane>(child) && !entities.HasBuffer<Game.Routes.SubRoute>(child) &&
            !entities.HasBuffer<Game.Vehicles.OwnedVehicle>(child);

        private bool IsMissingStaticPrefab(Entity prefab)
        {
            if (!m_Entities.HasComponent<PrefabData>(prefab) || m_Entities.GetComponentData<PrefabData>(prefab).m_Index >= 0)
                return false;
            try
            {
                PrefabID id = m_Prefabs.GetObsoleteID(prefab);
                return id.ToString().StartsWith(nameof(StaticObjectPrefab) + ":", StringComparison.Ordinal) &&
                    !m_Prefabs.TryGetPrefab(id, out _);
            }
            catch (ArgumentOutOfRangeException)
            {
                return false;
            }
        }
    }
}
