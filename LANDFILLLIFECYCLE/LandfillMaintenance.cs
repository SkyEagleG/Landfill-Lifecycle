using System;
using System.Collections.Generic;
using Colossal.Serialization.Entities;
using Colossal.UI.Binding;
using Game.Common;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    public struct LandfillCoverExpectation : IComponentData, ISerializable
    {
        public Entity Source;
        public int Kind;

        public void Serialize<T>(T writer) where T : IWriter
        {
            writer.Write(Source);
            writer.Write(Kind);
        }

        public void Deserialize<T>(T reader) where T : IReader
        {
            reader.Read(out Source);
            reader.Read(out Kind);
        }
    }

    internal enum MaintenanceAction { CheckVisuals = 1, RestoreVisuals, CheckMod, PrepareRemoval, Remove, VerifyRemoval }

    public partial class LandfillSurfacePrototype
    {
        private enum RemovalState { Idle, Prepared, Removing, Removed, Verified, Blocked }
        private sealed class RemovalTarget
        {
            internal Entity Facility, Cover, Source;
            internal List<float3> Ring;
            internal List<Entity> Children;
        }

        private EntityQuery m_ModSites, m_AllCoverMarkers;
        private ComponentType[] m_ModSiteTypes;
        private readonly List<Entity> m_VisualRepairs = new List<Entity>();
        private Entity m_VisualRepairSite;
        private int m_VisualRepairCount, m_RemovalFrames;
        private MaintenanceAction? m_MaintenanceAction;
        private RemovalState m_RemovalState;
        private List<RemovalTarget> m_PreparedCovers;
        private HashSet<Entity> m_PreparedSites;

        internal string VisualReport { get; private set; } = "";
        internal string IntegrityReport { get; private set; } = "";
        internal string RemovalReport { get; private set; } = "";
        internal int RemovalStatus => (int)m_RemovalState;
        internal bool CanRestoreVisuals { get; private set; }
        internal bool MaintenanceLocksWork => m_RemovalState >= RemovalState.Removing ||
            m_VisualRepairSite != Entity.Null || m_VisualRepairs.Count > 0;

        private void InitializeMaintenance()
        {
            m_ModSiteTypes = new[]
            {
                ComponentType.ReadOnly<LandfillClosureState>(), ComponentType.ReadOnly<LandfillCappingPlan>(),
                ComponentType.ReadOnly<LandfillCoverExpectation>(), ComponentType.ReadOnly<LandfillConversionState>(),
                ComponentType.ReadOnly<LandfillConversionWork>(), ComponentType.ReadOnly<LandfillConversionTransition>(),
                ComponentType.ReadOnly<LandfillMaterialInventory>(), ComponentType.ReadOnly<LandfillWorkPolicy>(),
                ComponentType.ReadOnly<LandfillWastePropSuppression>(), ComponentType.ReadOnly<LandfillDevelopmentPropState>()
            };
            const EntityQueryOptions options = EntityQueryOptions.IncludeDisabledEntities | EntityQueryOptions.IncludePrefab;
            m_ModSites = GetEntityQuery(new EntityQueryDesc { Any = m_ModSiteTypes, Options = options });
            m_AllCoverMarkers = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<LandfillTestCover>() },
                Options = options
            });
        }

        private void ResetMaintenance()
        {
            m_MaintenanceAction = null;
            m_RemovalState = RemovalState.Idle;
            m_PreparedCovers = null;
            m_PreparedSites = null;
            m_RemovalFrames = 0;
            m_VisualRepairs.Clear();
            m_VisualRepairSite = Entity.Null;
            m_VisualRepairCount = 0;
            CanRestoreVisuals = false;
            VisualReport = IntegrityReport = RemovalReport = "";
        }

        private void RememberCover(Entity facility, int kind)
        {
            var expectation = new LandfillCoverExpectation { Source = m_Source, Kind = kind };
            if (EM.HasComponent<LandfillCoverExpectation>(facility)) EM.SetComponentData(facility, expectation);
            else EM.AddComponentData(facility, expectation);
        }

        internal void RequestMaintenance(int action)
        {
            if (InGame && Mod.CurrentSettings?.EnableLandfillMaintenance == true && !m_MaintenanceAction.HasValue &&
                action >= (int)MaintenanceAction.CheckVisuals && action <= (int)MaintenanceAction.VerifyRemoval)
                m_MaintenanceAction = (MaintenanceAction)action;
        }

        internal void ProcessMaintenanceRequest()
        {
            if (!m_MaintenanceAction.HasValue) return;
            MaintenanceAction action = m_MaintenanceAction.Value;
            m_MaintenanceAction = null;
            if (!InGame || Mod.CurrentSettings?.EnableLandfillMaintenance != true) return;
            try
            {
                if (action == MaintenanceAction.VerifyRemoval)
                {
                    Require(m_RemovalState == RemovalState.Removed || m_RemovalState == RemovalState.Verified,
                        "Finish removing mod data before verifying");
                    VerifyRemovalCensus();
                    m_RemovalState = RemovalState.Verified;
                    RemovalReport = "Verified. Save the city as a new file, then disable the mod for that copy.";
                    Mod.log.Info("MAINTENANCE REMOVAL VERIFIED");
                    return;
                }
                Require(!MaintenanceLocksWork, "Another maintenance action is underway or the save is ready for removal");
                Require(!Busy && !HasTimedStage && m_CappingStep == CappingStep.None && IsToolQueueClear(),
                    "Finish active cover operations and switch to the normal selection tool");
                if (action == MaintenanceAction.CheckVisuals || action == MaintenanceAction.RestoreVisuals)
                    InspectVisuals(action == MaintenanceAction.RestoreVisuals);
                else if (action == MaintenanceAction.CheckMod)
                    CheckModIntegrity();
                else
                    PrepareOrRemove(action == MaintenanceAction.Remove);
            }
            catch (InvalidOperationException error)
            {
                if (action == MaintenanceAction.CheckVisuals || action == MaintenanceAction.RestoreVisuals)
                {
                    CanRestoreVisuals = false;
                    VisualReport = error.Message;
                }
                else if (action == MaintenanceAction.CheckMod)
                    IntegrityReport = error.Message;
                else
                {
                    if (m_RemovalState == RemovalState.Prepared) m_RemovalState = RemovalState.Idle;
                    RemovalReport = error.Message;
                }
                Mod.log.Info($"MAINTENANCE {action} refused: {error.Message}");
            }
        }

        private RemovalTarget ReadOwnedCover(Entity cover)
        {
            var tag = EM.GetComponentData<LandfillTestCover>(cover);
            Entity facility = tag.Facility;
            Require(m_Closure.IsLandfill(facility), $"Cover {cover.Index} has no verified landfill");
            Require(Live(cover) && tag.Version == 1 && FindTagged(facility) == cover,
                $"Landfill {facility.Index}: duplicate, temporary, or unsupported cover");
            Require(IsKnownCover(cover, KnownCoverPrefabs()) && !HasOtherSubElements(cover), $"Landfill {facility.Index}: unexpected cover or attachments");
            Entity source = Source(facility);
            var ring = Ring(source);
            Require(tag.Source == source && Matches(cover, ring), $"Landfill {facility.Index}: source or cover boundary changed");
            if (HasCappingPlan(facility))
                Require(EM.GetComponentData<LandfillCappingPlan>(facility).Cover == cover,
                    $"Landfill {facility.Index}: cover does not match the capping plan");
            if (EM.HasComponent<LandfillCoverExpectation>(facility))
            {
                var expected = EM.GetComponentData<LandfillCoverExpectation>(facility);
                Require(expected.Source == source && TryResolveCover((CoverKind)expected.Kind, out Entity expectedPrefab) &&
                    IsCover(cover, expectedPrefab),
                    $"Landfill {facility.Index}: committed cover type or source changed");
            }
            var links = new HashSet<Entity>();
            Require(TryReadCoverLinks(cover, links), $"Landfill {facility.Index}: invalid cover links");
            foreach (Entity child in links)
                Require(Live(child) && CoverChildProblem(child, cover) == null,
                    $"Landfill {facility.Index}: an attached entity could not be verified");
            return new RemovalTarget { Facility = facility, Cover = cover, Source = source, Ring = ring, Children = new List<Entity>(links) };
        }

        private bool CanRecreateCover(Entity facility, Entity previous)
        {
            if ((previous != Entity.Null && EM.Exists(previous)) || m_Closure.GetPhase(facility) == LandfillLifecyclePhase.Operating ||
                !EM.HasComponent<LandfillCoverExpectation>(facility)) return false;
            var expected = EM.GetComponentData<LandfillCoverExpectation>(facility);
            return TryResolveCover((CoverKind)expected.Kind, out _) && expected.Source == Source(facility);
        }

        private void InspectVisuals(bool restore)
        {
            var repairs = new HashSet<Entity>();
            var issues = new List<string>();
            int coversChecked = 0;
            using var covers = m_AllCoverMarkers.ToEntityArray(Allocator.Temp);
            foreach (Entity cover in covers)
            {
                coversChecked++;
                try
                {
                    var owned = ReadOwnedCover(cover);
                    if (EM.HasComponent<Hidden>(cover))
                    {
                        issues.Add($"Landfill {owned.Facility.Index}: verified cover is hidden.");
                        repairs.Add(owned.Facility);
                    }
                }
                catch (InvalidOperationException error) { issues.Add(error.Message); }
            }
            using var sites = m_ModSites.ToEntityArray(Allocator.Temp);
            foreach (Entity site in sites)
            {
                if (!m_Closure.IsLandfill(site) || !HasCappingPlan(site)) continue;
                try
                {
                    Entity previous = EM.GetComponentData<LandfillCappingPlan>(site).Cover;
                    if (FindTagged(site) != Entity.Null) continue;
                    bool known = CanRecreateCover(site, previous);
                    issues.Add($"Landfill {site.Index}: cover missing. " +
                        (known ? "Recorded cover can be recreated." : "The original cover type or ownership cannot be verified."));
                    if (known) repairs.Add(site);
                }
                catch (InvalidOperationException error) { issues.Add(error.Message); }
            }
            CanRestoreVisuals = repairs.Count > 0;
            VisualReport = issues.Count == 0 ? $"Visual integrity passed. Verified {coversChecked} marked covers." :
                $"{issues.Count} visual issue(s). {repairs.Count} can be restored. " +
                string.Join(" ", issues.GetRange(0, Math.Min(issues.Count, 5)));
            if (!restore) return;
            Require(CanRestoreVisuals, "There are no verified visual repairs to run");
            foreach (Entity site in repairs) m_VisualRepairs.Add(site);
            m_VisualRepairCount = 0;
            CanRestoreVisuals = false;
            VisualReport = $"Restoring {repairs.Count} verified landfill cover(s).";
        }

        private bool ProcessVisualRepair()
        {
            if (m_VisualRepairs.Count == 0) return false;
            Entity site = m_VisualRepairs[0];
            m_VisualRepairs.RemoveAt(0);
            m_VisualRepairSite = site;
            try
            {
                Require(IsToolQueueClear(), "An editing tool or preview is active");
                Require(m_Closure.IsLandfill(site), "The landfill no longer exists");
                Entity current = FindTagged(site);
                if (current != Entity.Null)
                {
                    ReadOwnedCover(current);
                    if (EM.HasComponent<Hidden>(current))
                    {
                        EM.RemoveComponent<Hidden>(current);
                        if (!EM.HasComponent<BatchesUpdated>(current)) EM.AddComponent<BatchesUpdated>(current);
                    }
                    FinishVisualRepair();
                }
                else
                {
                    Require(HasCappingPlan(site) && CanRecreateCover(site, EM.GetComponentData<LandfillCappingPlan>(site).Cover),
                        "The original cover or landfill source changed");
                    m_Request = site;
                    int kind = EM.GetComponentData<LandfillCoverExpectation>(site).Kind;
                    Begin(timed: false, coverKind: (CoverKind)kind);
                }
            }
            catch (InvalidOperationException error)
            {
                m_EndMessage = error.Message;
                Release();
            }
            return true;
        }

        private void FinishVisualRepair()
        {
            m_VisualRepairSite = Entity.Null;
            m_VisualRepairCount++;
            VisualReport = m_VisualRepairs.Count > 0
                ? $"Restored {m_VisualRepairCount} cover(s). {m_VisualRepairs.Count} remaining."
                : $"Restored {m_VisualRepairCount} cover(s). Run the visual check again to review any remaining issues.";
        }

        private void CheckModIntegrity()
        {
            using var sites = m_ModSites.ToEntityArray(Allocator.Temp);
            int active = 0;
            foreach (Entity site in sites)
            {
                CheckSiteRecord(site);
                if (m_Closure.IsConversionRunning(site) || m_Closure.GetPhase(site) == LandfillLifecyclePhase.Capping) active++;
            }
            IntegrityReport = $"Checked {sites.Length} landfill records. Active lifecycle work: {active}.";
        }

        private void CheckSiteRecord(Entity site)
        {
            Require(m_Closure.IsLandfill(site), $"Entity {site.Index} has mod data but is not a verified landfill");
            if (EM.HasComponent<LandfillClosureState>(site))
                Require(EM.GetComponentData<LandfillClosureState>(site).m_Version == 1,
                    $"Landfill {site.Index} uses an unsupported lifecycle format");
            if (EM.HasComponent<LandfillConversionState>(site))
                Require(EM.GetComponentData<LandfillConversionState>(site).IsSupported,
                    $"Landfill {site.Index} uses an unsupported conversion format");
            if (EM.HasComponent<LandfillConversionWork>(site))
            {
                var work = EM.GetComponentData<LandfillConversionWork>(site);
                Require(m_Closure.GetPhase(site) == LandfillLifecyclePhase.Closed &&
                    math.isfinite(work.Area) && work.Area > 0 &&
                    EM.HasComponent<LandfillConversionState>(site) &&
                    LandfillConversionState.IsTemplate(EM.GetComponentData<LandfillConversionState>(site).Selected),
                    $"Landfill {site.Index}: conversion record does not match a closed site and a supported plan");
            }
            if (EM.HasComponent<LandfillConversionTransition>(site) &&
                EM.GetComponentData<LandfillConversionTransition>(site).Active)
                Require(EM.HasComponent<LandfillConversionWork>(site) &&
                    EM.GetComponentData<LandfillConversionWork>(site).Step == ConversionStep.Converted,
                    $"Landfill {site.Index}: redesign or demolition has no completed conversion");
            if (EM.HasComponent<LandfillCoverExpectation>(site))
                Require(HasCappingPlan(site), $"Landfill {site.Index}: cover expectation has no capping plan");
        }

        private void PrepareOrRemove(bool remove)
        {
            if (remove) Require(m_RemovalState == RemovalState.Prepared, "Prepare for removal again before confirming");
            var sites = new HashSet<Entity>();
            var targets = new List<RemovalTarget>();
            var seenChildren = new HashSet<Entity>();
            using var siteEntities = m_ModSites.ToEntityArray(Allocator.Temp);
            using var markers = m_AllCoverMarkers.ToEntityArray(Allocator.Temp);
            foreach (Entity site in siteEntities)
            {
                CheckSiteRecord(site);
                Require(!m_Closure.IsConversionRunning(site), $"Landfill {site.Index}: finish or abort active conversion work first");
                if (HasCappingPlan(site)) CheckMissingCoverForRemoval(site);
                sites.Add(site);
            }
            foreach (Entity cover in markers)
            {
                var target = ReadOwnedCover(cover);
                foreach (var child in target.Children)
                    Require(seenChildren.Add(child), "Two covers refer to the same attached entity");
                targets.Add(target);
            }

            if (!remove)
            {
                m_PreparedSites = sites;
                m_PreparedCovers = targets;
                m_RemovalState = RemovalState.Prepared;
                RemovalReport = $"Ready. Removal will clear mod data from {sites.Count} landfill(s) and remove {targets.Count} verified cover(s).";
                return;
            }
            Require(m_PreparedSites.SetEquals(sites) && SameRemovalCensus(targets),
                "The set of records or owned covers changed. Prepare for removal again");
            m_PreparedCovers = targets;
            m_RemovalState = RemovalState.Removing;
            m_RemovalFrames = 0;
            RemovalReport = "Waiting for the game to remove the verified covers.";
            foreach (var target in targets) EM.AddComponent<Deleted>(target.Cover);
        }

        private void CheckMissingCoverForRemoval(Entity site)
        {
            if (FindTagged(site) != Entity.Null) return;
            Entity previous = EM.GetComponentData<LandfillCappingPlan>(site).Cover;
            Require(previous == Entity.Null || !EM.Exists(previous),
                $"Landfill {site.Index}: a live cover lacks its verified marker");

            var ring = Ring(Source(site));
            var coverPrefabs = KnownCoverPrefabs();
            using var all = m_Surfaces.ToEntityArray(Allocator.Temp);
            Require(all.Length <= 20000, "Surface census limit; cannot verify the missing cover");
            foreach (Entity area in all)
                Require(!IsKnownCover(area, coverPrefabs) || !Matches(area, ring),
                    $"Landfill {site.Index}: a matching surface has no verified marker. Inspect it before removal");
        }

        private bool SameRemovalCensus(List<RemovalTarget> current)
        {
            if (current.Count != m_PreparedCovers.Count) return false;
            foreach (var target in current)
            {
                var previous = m_PreparedCovers.Find(candidate => candidate.Cover == target.Cover);
                if (previous == null || previous.Source != target.Source || previous.Facility != target.Facility ||
                    !Matches(target.Source, previous.Ring) ||
                    !new HashSet<Entity>(previous.Children).SetEquals(target.Children)) return false;
            }
            return true;
        }

        private bool AdvanceRemoval()
        {
            if (m_RemovalState < RemovalState.Removing) return false;
            if (m_RemovalState != RemovalState.Removing) return true;
            try
            {
                if (m_PreparedCovers.Exists(target => EM.Exists(target.Cover) || target.Children.Exists(child => EM.Exists(child))))
                {
                    Require(++m_RemovalFrames <= 360, "The game did not confirm all cover deletions. Keep the mod installed and inspect the save");
                    return true;
                }
                VerifyOriginalAreas();
                Require(m_AllCoverMarkers.IsEmptyIgnoreFilter, "Unexpected cover markers remain. Keep the mod installed");
                using var current = m_ModSites.ToEntityArray(Allocator.Temp);
                Require(m_PreparedSites.SetEquals(current), "Landfill data changed during removal. Keep the mod installed");
                foreach (Entity site in current) CheckSiteRecord(site);
                using (var hidden = EM.CreateEntityQuery(ComponentType.ReadOnly<LandfillHiddenPlaceholder>()))
                using (var placeholders = hidden.ToEntityArray(Allocator.Temp))
                    foreach (Entity entity in placeholders) MissingLandfillPropSweep.Restore(EM, entity);
                foreach (Entity site in current)
                    foreach (var type in m_ModSiteTypes)
                        if (EM.HasComponent(site, type)) EM.RemoveComponent(site, type);
                m_RemovalState = RemovalState.Removed;
                RemovalReport = "Mod records and verified covers were removed. Run Verify removal integrity before saving.";
                Mod.log.Info("MAINTENANCE REMOVAL COMPLETE");
            }
            catch (InvalidOperationException error)
            {
                m_RemovalState = RemovalState.Blocked;
                RemovalReport = error.Message;
                Mod.log.Warn($"MAINTENANCE REMOVAL BLOCKED: {error.Message}");
            }
            return true;
        }

        private void VerifyOriginalAreas()
        {
            foreach (var target in m_PreparedCovers)
                Require(m_Closure.IsLandfill(target.Facility) && Source(target.Facility) == target.Source &&
                    Matches(target.Source, target.Ring), $"Landfill {target.Facility.Index}: original storage boundary changed. Keep the mod installed");
        }

        private void VerifyRemovalCensus()
        {
            Require(m_ModSites.IsEmptyIgnoreFilter && m_AllCoverMarkers.IsEmptyIgnoreFilter,
                "Mod components remain. Keep the mod installed");
            foreach (var target in m_PreparedCovers)
                Require(!EM.Exists(target.Cover) && target.Children.TrueForAll(child => !EM.Exists(child)),
                    "A removed cover or one of its children is still present. Keep the mod installed");
            VerifyOriginalAreas();
        }
    }

    public partial class LandfillLifecycleUISystem
    {
        private ValueBinding<bool> m_ShowMaintenance, m_CanRestoreVisuals;
        private ValueBinding<int> m_RemovalStatus;
        private ValueBinding<string> m_VisualReport, m_IntegrityReport, m_RemovalReport;

        private void RegisterMaintenanceBindings()
        {
            AddBinding(m_ShowMaintenance = new ValueBinding<bool>(Group, "showMaintenance", false));
            AddBinding(m_CanRestoreVisuals = new ValueBinding<bool>(Group, "canRestoreVisuals", false));
            AddBinding(m_RemovalStatus = new ValueBinding<int>(Group, "removalStatus", 0));
            AddBinding(m_VisualReport = new ValueBinding<string>(Group, "visualReport", ""));
            AddBinding(m_IntegrityReport = new ValueBinding<string>(Group, "integrityReport", ""));
            AddBinding(m_RemovalReport = new ValueBinding<string>(Group, "removalReport", ""));
            AddBinding(new TriggerBinding<int>(Group, "maintenance", m_Surface.RequestMaintenance));
        }

        private void PublishMaintenance()
        {
            m_ShowMaintenance.Update(Mod.CurrentSettings?.EnableLandfillMaintenance == true);
            m_CanRestoreVisuals.Update(m_Surface.CanRestoreVisuals);
            m_RemovalStatus.Update(m_Surface.RemovalStatus);
            m_VisualReport.Update(m_Surface.VisualReport);
            m_IntegrityReport.Update(m_Surface.IntegrityReport);
            m_RemovalReport.Update(m_Surface.RemovalReport);
        }
    }
}

