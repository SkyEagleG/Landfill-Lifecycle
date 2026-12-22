using System;
using System.Collections.Generic;
using Colossal.Serialization.Entities;
using Game;
using Game.Areas;
using Game.Common;
using Game.Notifications;
using Game.Prefabs;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;

namespace LANDFILLLIFECYCLE
{
    public sealed partial class LandfillAreaPlacementOverride : GameSystemBase
    {
        private EntityQuery m_LotErrors, m_AllErrors;
        private ToolSystem m_Tools;
        private PrefabSystem m_Prefabs;
        private LandfillClosureSystem m_Closure;
        private Entity m_Facility, m_WaivedPreview;
        private Entity m_LastLoggedPreview;
        private readonly HashSet<Entity> m_AllowedTargets = new HashSet<Entity>();
        private readonly List<Entity> m_WaivedTargets = new List<Entity>();

        private static bool DevelopmentEnabled => Mod.CurrentSettings?.EnableLandfillMaintenance == true &&
            Mod.CurrentSettings.EnableDevelopmentStateReset;

        internal bool EnabledFor(Entity facility) => DevelopmentEnabled && facility != Entity.Null && m_Facility == facility;

        internal void Toggle(Entity facility)
        {
            if (!DevelopmentEnabled || !m_Closure.IsLandfill(facility) ||
                m_Closure.GetPhase(facility) != LandfillLifecyclePhase.Operating) return;
            RestorePreviewError();
            m_Facility = EnabledFor(facility) ? Entity.Null : facility;
        }

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Tools = World.GetOrCreateSystemManaged<ToolSystem>();
            m_Prefabs = World.GetOrCreateSystemManaged<PrefabSystem>();
            m_Closure = World.GetOrCreateSystemManaged<LandfillClosureSystem>();
            m_LotErrors = GetEntityQuery(ComponentType.ReadOnly<Error>(), ComponentType.ReadOnly<Storage>(),
                ComponentType.ReadOnly<Area>(), ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<PrefabRef>(),
                ComponentType.Exclude<Deleted>());
            m_AllErrors = GetEntityQuery(ComponentType.ReadOnly<Error>());
        }

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            m_Facility = m_WaivedPreview = Entity.Null;
            m_LastLoggedPreview = Entity.Null;
            m_AllowedTargets.Clear();
            m_WaivedTargets.Clear();
        }

        protected override void OnUpdate()
        {
            RestorePreviewError();
            if (!EnabledFor(m_Facility) || !(m_Tools.activeTool is AreaToolSystem) ||
                !m_Closure.IsLandfill(m_Facility) || m_Closure.GetPhase(m_Facility) != LandfillLifecyclePhase.Operating)
                return;
            if (m_LotErrors.IsEmptyIgnoreFilter) return;
            using var previews = m_LotErrors.ToEntityArray(Allocator.Temp);
            if (previews.Length != 1 || !IsSelectedLotEdit(previews[0])) return;
            Entity preview = previews[0];
            if (!EntityManager.HasBuffer<IconElement>(preview)) return;
            var icons = EntityManager.GetBuffer<IconElement>(preview, true);
            int recognized = 0;
            m_AllowedTargets.Clear();
            bool distance = false, cityLimits = false, water = false, surface = false;
            foreach (var element in icons)
            {
                Entity icon = element.m_Icon;
                if (!EntityManager.HasComponent<Icon>(icon) || EntityManager.HasComponent<Deleted>(icon) ||
                    !EntityManager.HasComponent<Temp>(icon) || !EntityManager.HasComponent<PrefabRef>(icon)) continue;
                if (EntityManager.GetComponentData<Icon>(icon).m_Priority != IconPriority.Error) continue;
                Entity prefab = EntityManager.GetComponentData<PrefabRef>(icon).m_Prefab;
                if (!EntityManager.HasComponent<ToolErrorData>(prefab)) return;
                Entity target = EntityManager.HasComponent<Target>(icon) ?
                    EntityManager.GetComponentData<Target>(icon).m_Target : Entity.Null;
                switch (EntityManager.GetComponentData<ToolErrorData>(prefab).m_Error)
                {
                    case ErrorType.LongDistance when target == m_Facility:
                        distance = true;
                        break;
                    case ErrorType.ExceedsCityLimits when EntityManager.HasComponent<MapTile>(target):
                        cityLimits = true;
                        break;
                    case ErrorType.InWater when target == Entity.Null:
                        water = true;
                        break;
                    case ErrorType.OverlapExisting when IsStandaloneSurface(target):
                        surface = true;
                        break;
                    default:
                        return;
                }
                if (target != Entity.Null) m_AllowedTargets.Add(target);
                recognized++;
            }
            if (recognized == 0) return;
            // Native validation puts Error on both the edit and its collision or
            // distance target. The area tool checks a global query for that mark.
            using var errors = m_AllErrors.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in errors)
            {
                if (entity == preview) continue;
                if (!m_AllowedTargets.Contains(entity) || HasOwnToolError(entity)) return;
            }
            foreach (Entity entity in errors)
            {
                if (entity == preview) continue;
                EntityManager.RemoveComponent<Error>(entity);
                m_WaivedTargets.Add(entity);
            }
            if (m_LastLoggedPreview != preview)
            {
                Mod.log.Info($"LANDFILL AREA PLACEMENT OVERRIDE facility={m_Facility} preview={preview} distance={distance} cityLimits={cityLimits} water={water} surface={surface}");
                m_LastLoggedPreview = preview;
            }
            EntityManager.RemoveComponent<Error>(preview);
            m_WaivedPreview = preview;
        }

        private bool HasOwnToolError(Entity entity)
        {
            if (!EntityManager.HasBuffer<IconElement>(entity)) return false;
            foreach (var element in EntityManager.GetBuffer<IconElement>(entity, true))
            {
                Entity icon = element.m_Icon;
                if (EntityManager.HasComponent<Icon>(icon) && EntityManager.HasComponent<Temp>(icon) &&
                    !EntityManager.HasComponent<Deleted>(icon) &&
                    EntityManager.GetComponentData<Icon>(icon).m_Priority == IconPriority.Error) return true;
            }
            return false;
        }

        private bool IsSelectedLotEdit(Entity preview)
        {
            Temp temp = EntityManager.GetComponentData<Temp>(preview);
            var original = temp.m_Original;
            if ((temp.m_Flags & TempFlags.Modify) == 0 ||
                (temp.m_Flags & (TempFlags.Create | TempFlags.Delete | TempFlags.Replace | TempFlags.Upgrade | TempFlags.Cancel)) != 0 ||
                EntityManager.HasComponent<Warning>(preview) || EntityManager.HasComponent<Override>(preview) ||
                !EntityManager.HasComponent<Storage>(original) || EntityManager.HasComponent<Deleted>(original) ||
                !EntityManager.HasComponent<Owner>(original) || EntityManager.GetComponentData<Owner>(original).m_Owner != m_Facility ||
                !EntityManager.HasComponent<PrefabRef>(original)) return false;
            Entity prefab = EntityManager.GetComponentData<PrefabRef>(original).m_Prefab;
            return EntityManager.GetComponentData<PrefabRef>(preview).m_Prefab == prefab &&
                m_Prefabs.TryGetPrefab<LotPrefab>(prefab, out var lot) &&
                string.Equals(lot.name, "Landfill Site Lot", StringComparison.Ordinal);
        }

        private bool IsStandaloneSurface(Entity target) =>
            EntityManager.HasComponent<Surface>(target) && !EntityManager.HasComponent<Temp>(target) &&
            !EntityManager.HasComponent<Deleted>(target) && !EntityManager.HasComponent<Owner>(target) &&
            !EntityManager.HasComponent<Storage>(target) && !EntityManager.HasComponent<Game.Objects.Attached>(target) &&
            !EntityManager.HasComponent<LandfillTestCover>(target) && !EntityManager.HasComponent<LandfillExteriorCover>(target);

        internal void RestorePreviewError()
        {
            if (EntityManager.HasComponent<Temp>(m_WaivedPreview) && !EntityManager.HasComponent<Deleted>(m_WaivedPreview) &&
                !EntityManager.HasComponent<Error>(m_WaivedPreview))
                EntityManager.AddComponent<Error>(m_WaivedPreview);
            m_WaivedPreview = Entity.Null;
            foreach (Entity target in m_WaivedTargets)
            {
                if (EntityManager.Exists(target) && !EntityManager.HasComponent<Deleted>(target) &&
                    !EntityManager.HasComponent<Error>(target)) EntityManager.AddComponent<Error>(target);
            }
            m_WaivedTargets.Clear();
        }
    }

    public sealed partial class LandfillAreaPlacementRestore : GameSystemBase
    {
        private LandfillAreaPlacementOverride m_Override;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Override = World.GetOrCreateSystemManaged<LandfillAreaPlacementOverride>();
        }

        protected override void OnUpdate() => m_Override.RestorePreviewError();
    }
}
