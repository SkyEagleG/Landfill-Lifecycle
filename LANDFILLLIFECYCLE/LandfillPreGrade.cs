using System;
using System.Collections.Generic;
using Colossal.Serialization.Entities;
using Colossal.UI.Binding;
using Game.Areas;
using Game.Common;
using Game.Economy;
using Game.Prefabs;
using Unity.Entities;
using SubArea = Game.Areas.SubArea;

namespace LANDFILLLIFECYCLE
{
    public struct LandfillPreGrade : IComponentData, ISerializable
    {
        internal bool EmptyAvailable;

        public void Serialize<T>(T writer) where T : IWriter => writer.Write(EmptyAvailable);
        public void Deserialize<T>(T reader) where T : IReader => reader.Read(out EmptyAvailable);
    }

    public partial class LandfillClosureSystem
    {
        internal static bool PreGradeHolding(EntityManager manager, Entity facility) =>
            manager.HasComponent<LandfillPreGrade>(facility) &&
            !manager.GetComponentData<LandfillPreGrade>(facility).EmptyAvailable;

        internal bool SetPreGradeStorage(Entity facility, bool full)
        {
            if (!TryReadStorage(facility, out long waste, out long capacity))
                throw new InvalidOperationException("Live landfill storage is unavailable.");
            var areas = new List<(Entity Entity, Storage Current, int Amount)>();
            long areaCapacity = 0;
            if (EntityManager.HasBuffer<SubArea>(facility))
                foreach (var link in EntityManager.GetBuffer<SubArea>(facility, true))
                {
                    Entity area = link.m_Area;
                    if (!EntityManager.HasComponent<Storage>(area)) continue;
                    if (!EntityManager.HasComponent<Owner>(area) ||
                        EntityManager.GetComponentData<Owner>(area).m_Owner != facility ||
                        areas.Exists(verified => verified.Entity == area))
                        throw new InvalidOperationException("A storage area is shared, duplicated, or owned by another building.");
                    Entity prefab = EntityManager.GetComponentData<PrefabRef>(area).m_Prefab;
                    var definition = EntityManager.GetComponentData<StorageAreaData>(prefab);
                    if (definition.m_Resources != Resource.Garbage)
                        throw new InvalidOperationException("This landfill has a storage area that is not dedicated to garbage.");
                    int limit = AreaUtils.CalculateStorageCapacity(EntityManager.GetComponentData<Geometry>(area), definition);
                    areaCapacity += limit;
                    areas.Add((area, EntityManager.GetComponentData<Storage>(area), full ? limit : 0));
                }
            long buildingWaste = full ? capacity - areaCapacity : 0;
            if (!EntityManager.HasBuffer<Resources>(facility) || buildingWaste < 0 || buildingWaste > int.MaxValue)
                throw new InvalidOperationException("The main building’s garbage storage could not be verified.");
            int current = EconomyUtils.GetResources(Resource.Garbage, EntityManager.GetBuffer<Resources>(facility, true));
            bool changed = current != buildingWaste;
            foreach (var (entity, original, amount) in areas)
            {
                if (original.m_Amount == amount && (full || original.m_WorkAmount == 0)) continue;
                var updated = original;
                updated.m_Amount = amount;
                if (!full) updated.m_WorkAmount = 0;
                EntityManager.SetComponentData(entity, updated);
                RefreshFilledLotTerrain(entity);
                changed = true;
            }
            if (current != buildingWaste)
                EconomyUtils.SetResources(Resource.Garbage, EntityManager.GetBuffer<Resources>(facility), (int)buildingWaste);
            Mod.log.Info($"PRE-GRADE STORAGE site={facility} before={waste} target={(full ? capacity : 0)} capacity={capacity}");
            return changed;
        }
    }

    public sealed partial class LandfillPreparationSystem
    {
        internal void InvalidateStoredGradeAfterPreGradeStorageChange(Entity facility)
        {
            ResetPlatSurvey();
            EntityManager.RemoveComponent<LandfillGradingProfile>(facility);
            EntityManager.RemoveComponent<LandfillPreparationDraft>(facility);
            EntityManager.RemoveComponent<LandfillGradingMound>(facility);
            EntityManager.RemoveComponent<LandfillGradingSubsection>(facility);
            EntityManager.RemoveComponent<LandfillGradingTopsoil>(facility);
            EntityManager.RemoveComponent<LandfillCornerFinish>(facility);
            EntityManager.RemoveComponent<LandfillOutwardGradeCell>(facility);
        }
    }

    public partial class LandfillLifecycleUISystem
    {
        private enum PreGradeAction { Enable, Disable, OfferEmpty, Empty, HoldFull }
        private ValueBinding<bool> m_PreGradeFull;
        private ValueBinding<int> m_PreGradeMode;
        private ValueBinding<bool> m_PreGradeEditable;
        private ValueBinding<string> m_PreGradeResult;
        private Entity m_PreGradeResultSite;
        private string m_LastPreGradeResult = "";

        private void RegisterPreGradeBindings()
        {
            AddBinding(m_PreGradeMode = new ValueBinding<int>(Group, "preGradeMode", 0));
            AddBinding(m_PreGradeFull = new ValueBinding<bool>(Group, "preGradeFull", false));
            AddBinding(m_PreGradeEditable = new ValueBinding<bool>(Group, "preGradeEditable", false));
            AddBinding(m_PreGradeResult = new ValueBinding<string>(Group, "preGradeResult", ""));
            AddBinding(new TriggerBinding<string, int>(Group, "preGradeAction", ApplyPreGradeAction));
        }

        private void PublishPreGrade(Entity site)
        {
            bool operating = m_Closure.IsLandfill(site) && m_Closure.GetPhase(site) == LandfillLifecyclePhase.Operating;
            bool hasMode = operating && EntityManager.HasComponent<LandfillPreGrade>(site);
            m_PreGradeFull.Update(operating && m_Closure.TryReadStorage(site,out var stored,out var capacity) && capacity>0 && stored>=capacity);
            m_PreGradeMode.Update(!operating ? 0 : !hasMode ? 1 : LandfillClosureSystem.PreGradeHolding(EntityManager, site) ? 2 : 3);
            m_PreGradeEditable.Update(operating && LandfillManagementController.IsOpen && PreGradeAvailable(site));
            if (m_PreGradeResultSite == site && !operating) m_LastPreGradeResult = "";
            m_PreGradeResult.Update(m_PreGradeResultSite == site ? m_LastPreGradeResult : "");
        }

        private bool PreGradeAvailable(Entity site) => m_RecommendationSearchSite != site &&
            !(m_RecommendationReviewSite == site && m_RecommendationReviewResult == "checking") &&
            !m_Surface.Busy && !m_Surface.MaintenanceLocksWork &&
            !m_Surface.HasCappingPlan(site) && m_Preparation.PlatSurveyProgress == 0 &&
            m_EngineerCheckSite != site && m_DraftSaveRequest == null &&
            !EntityManager.HasComponent<LandfillOutwardConstructionWork>(site) &&
            (!m_Preparation.TryRead(site, out var project) || project.Phase == PreparationPhase.Surveyed && !project.CoverQueued);

        private void ApplyPreGradeAction(string key, int action)
        {
            Entity site = GetSelected();
            if (!LandfillManagementController.IsOpen || !m_Closure.IsLandfill(site) ||
                key != LandfillKey(site) || m_Closure.GetPhase(site) != LandfillLifecyclePhase.Operating) return;
            m_PreGradeResultSite = site;
            m_LastPreGradeResult = "Finish or abort the active work before changing Pre-grade mode.";
            if (!PreGradeAvailable(site)) return;
            bool hasMode = EntityManager.HasComponent<LandfillPreGrade>(site);
            bool held = LandfillClosureSystem.PreGradeHolding(EntityManager, site);
            try
            {
                switch ((PreGradeAction)action)
                {
                    case PreGradeAction.HoldFull when !held:
                    case PreGradeAction.Enable when !held:
                        if (World.GetExistingSystemManaged<LandfillProcessingPrototype>()?.QueryReady() != true ||
                            World.GetExistingSystemManaged<LandfillTransferProtection>()?.QueryReady() != true)
                            throw new InvalidOperationException("The processing and transfer hold is unavailable.");
                        bool onlyHold=action==(int)PreGradeAction.HoldFull;
                        if(onlyHold && (!m_Closure.TryReadStorage(site,out var stored,out var capacity)||capacity<=0||stored<capacity)){
                            m_LastPreGradeResult="The landfill is no longer full. No waste was added.";
                            break;
                        }
                        if (!onlyHold && m_Closure.SetPreGradeStorage(site, full: true))
                            m_Preparation.InvalidateStoredGradeAfterPreGradeStorageChange(site);
                        if(hasMode)EntityManager.SetComponentData(site,new LandfillPreGrade());
                        else EntityManager.AddComponentData(site, new LandfillPreGrade());
                        if(onlyHold){m_LastPreGradeResult="Full landfill held for grading. No waste added.";break;}
                        m_LastPreGradeResult = "Landfill filled and held for grading. Conduct a plat survey before choosing the grade.";
                        break;
                    case PreGradeAction.Disable when held:
                        EntityManager.RemoveComponent<LandfillPreGrade>(site);
                        m_LastPreGradeResult = "Pre-grade mode disabled. The landfill can process and transfer waste again.";
                        break;
                    case PreGradeAction.OfferEmpty when held:
                        EntityManager.SetComponentData(site, new LandfillPreGrade { EmptyAvailable = true });
                        m_LastPreGradeResult = "Pre-grade mode disabled. The Maintenance tab now offers Empty landfill.";
                        break;
                    case PreGradeAction.Empty when hasMode && !held:
                        if (m_Closure.SetPreGradeStorage(site, full: false))
                            m_Preparation.InvalidateStoredGradeAfterPreGradeStorageChange(site);
                        EntityManager.RemoveComponent<LandfillPreGrade>(site);
                        m_LastPreGradeResult = "Landfill emptied. Normal waste service can resume.";
                        break;
                }
            }
            catch (Exception error) when (error is InvalidOperationException || error is OverflowException)
            {
                m_LastPreGradeResult = error.Message;
            }
        }

#if LANDFILL_PREPARATION_TRIAL
        internal string ApplyPreGradeTrialAction(Entity site, int action)
        {
            ApplyPreGradeAction(LandfillKey(site), action);
            return m_LastPreGradeResult;
        }
#endif
    }
}
