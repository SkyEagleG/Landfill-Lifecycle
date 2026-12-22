using System;
using System.Collections.Generic;
using System.Linq;
using Colossal.Mathematics;
using Colossal.Serialization.Entities;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    public struct LandfillGradeHistoryCell : IBufferElementData, ISerializable
    {
        internal int2 Pixel;
        internal ushort Original, Committed;

        public void Serialize<T>(T writer) where T : IWriter
        {
            writer.Write(Pixel);
            writer.Write(Original);
            writer.Write(Committed);
        }

        public void Deserialize<T>(T reader) where T : IReader
        {
            reader.Read(out Pixel);
            reader.Read(out Original);
            reader.Read(out Committed);
        }
    }

    public struct LandfillRestoration : IComponentData, ISerializable
    {
        internal int Volume;
        internal uint Duration;
        public void Serialize<T>(T w) where T:IWriter {w.Write(Volume);w.Write(Duration);}
        public void Deserialize<T>(T r) where T:IReader {r.Read(out Volume);r.Read(out Duration);}
    }

    public struct LandfillRegradeWork : IComponentData, ISerializable
    {
        internal bool Original;
        internal uint Remaining;

        public void Serialize<T>(T writer) where T : IWriter
        {
            writer.Write(Original);
            writer.Write(Remaining);
        }

        public void Deserialize<T>(T reader) where T : IReader
        {
            reader.Read(out Original);
            reader.Read(out Remaining);
        }
    }

    public sealed partial class LandfillPreparationSystem
    {
        private const uint RegradeTicks = 20 * CoverStageClock.TicksPerSecond;
        private EntityQuery m_RegradeJobs;
        private Entity m_RegradeSurvey, m_RegradeResultSite;
        private bool m_RegradeSurveyComplete, m_RegradeRestoreReady;
        private string m_RegradeResult = "";

        internal void RecordAppliedGrade(Entity site, LandfillOutwardGradeCell[] cells)
        {
            var known = GradeHistory(site);
            foreach (var cell in cells)
                known[cell.Pixel] = new LandfillGradeHistoryCell
                {
                    Pixel = cell.Pixel,
                    Original = known.TryGetValue(cell.Pixel, out var first) ? first.Original : cell.RawBefore,
                    Committed = checked((ushort)(cell.RawBefore + cell.Units))
                };
            SaveGradeHistory(site, known.Values);
        }

        private Dictionary<int2, LandfillGradeHistoryCell> GradeHistory(Entity site)
        {
            var known = new Dictionary<int2, LandfillGradeHistoryCell>();
            if (EntityManager.HasBuffer<LandfillGradeHistoryCell>(site))
                foreach (var cell in EntityManager.GetBuffer<LandfillGradeHistoryCell>(site, true)) known[cell.Pixel] = cell;
            return known;
        }

        private void SaveGradeHistory(Entity site, IEnumerable<LandfillGradeHistoryCell> cells)
        {
            var buffer = EntityManager.HasBuffer<LandfillGradeHistoryCell>(site)
                ? EntityManager.GetBuffer<LandfillGradeHistoryCell>(site)
                : EntityManager.AddBuffer<LandfillGradeHistoryCell>(site);
            buffer.Clear();
            foreach (var cell in cells) buffer.Add(cell);
        }

        private bool HasBuiltGrade(Entity site, LandfillPreparationProject project) =>
            project.Phase == PreparationPhase.Ready && PlayerOutwardCellCount(site) > 0;

        private string RecordedGradeBlocker(Entity site, LandfillPreparationProject project, bool requireFull)
        {
            if (PlayerOutwardCellCount(site) <= 0) return "No recorded terrain changes are available to restore.";
            if (!EntityManager.Exists(project.Area)) return "The recorded landfill area no longer exists.";
            if (!EntityManager.HasBuffer<LandfillPreparationOutline>(site)) return "The original landfill outline is missing.";
            if (!SurveyOutlineMatches(site, project.Area)) return "The landfill boundary has changed. Restore the original outline before resetting.";
            if (!m_Closure.TryReadStorage(site, out long waste, out long capacity))
                return "Unable to read landfill storage. Wait for the site to finish updating and retry.";
            if (capacity != project.Capacity)
                return $"Capacity changed from {project.Capacity:N0} kg to {capacity:N0} kg. Restore the recorded capacity first.";
            if (requireFull && waste < capacity)
                return $"The landfill is {capacity-waste:N0} kg short of full ({waste:N0} of {capacity:N0} kg). Council review requires full storage.";
            return "";
        }

        private string RegradeBlocker(Entity site, LandfillPreparationProject project, bool original, bool restoringAfterUncap = false)
        {
            var phase=m_Closure.GetPhase(site);
            if (phase != LandfillLifecyclePhase.Operating) return $"The landfill is {phase}. Return it to Operating before regrading.";
            if (m_Surface.HasCappingPlan(site)) return "Remove the existing cover before regrading.";
            if (m_Surface.Busy) return "Wait for the surface tool to finish.";
            if (m_Surface.MaintenanceLocksWork) return "Finish the active maintenance work first.";
            if (project.CoverQueued) return "A cover is queued. Finish or cancel Capping first.";
            if (EntityManager.HasComponent<LandfillOutwardConstructionWork>(site)) return "Finish the active slope construction first.";
            if (project.Phase != PreparationPhase.Ready) return "The grade is not ready for restoration.";
            var reason=RecordedGradeBlocker(site,project,!(restoringAfterUncap && original));
            if(reason.Length!=0) return reason;
            if (!original && EntityManager.HasBuffer<LandfillCornerFenceHold>(project.Area))
                return "Use the original grade to reopen a site with exterior fence and surface work.";
            return "";
        }

        internal string ReadDevelopmentGradeResetBlocker(Entity site)
        {
            if (Mod.CurrentSettings?.ShowDevelopmentTab != true ||
                Mod.CurrentSettings.EnableDevelopmentStateReset != true)
                return "Enable Development and development state reset in Options.";
            if (m_Closure.GetPhase(site) == LandfillLifecyclePhase.Closed)
                return "Use Reset capping first to remove the cover and return the landfill to Operating.";
            if (!TryRead(site, out var project) || !HasBuiltGrade(site, project))
                return "Select an Operating landfill with a completed recorded grade. Remove any cap first.";
            if (!m_RegradeJobs.IsEmptyIgnoreFilter || PlatSurveyProgress > 0)
                return "Wait for the current survey or regrade to finish.";
            return RegradeBlocker(site, project, original: true, restoringAfterUncap: true);
        }

        internal int ReadOriginalGradeResetProgress(Entity site)
        {
            if (site == Entity.Null || EntityManager.HasComponent<LandfillResetApproval>(site) || !EntityManager.HasComponent<LandfillRegradeWork>(site) ||
                !EntityManager.GetComponentData<LandfillRegradeWork>(site).Original) return 0;
            return m_RegradeSurvey == site && PlatSurveyProgress > 0 ? PlatSurveyProgress : 95;
        }

        internal string ReadRegradeState(Entity site, out string blocker)
        {
            blocker="";
            if (!TryRead(site, out var project)) return "";
            bool pending = EntityManager.HasComponent<LandfillRegradeWork>(site);
            if (!pending && project.Phase == PreparationPhase.Surveyed) return "";
            bool capped=m_Closure.GetPhase(site)==LandfillLifecyclePhase.Closed;
            if(pending && EntityManager.HasComponent<LandfillRestoration>(site)){
                var job=EntityManager.GetComponentData<LandfillRegradeWork>(site);
                var cost=EntityManager.GetComponentData<LandfillRestoration>(site);
                return $"[4,{job.Remaining},{cost.Duration},0,0,0,{cost.Volume}]";
            }
            if(!pending && HasBuiltGrade(site,project) && !capped && Mod.CurrentSettings?.AllowLandfillRegrading!=true){
                blocker=RegradeBlocker(site,project,true);
                return "[0,0,0,0,0,0]";
            }
            if (!pending && (Mod.CurrentSettings?.AllowLandfillRegrading != true ||
                !HasBuiltGrade(site,project) && !capped)) return "";
            if (pending && EntityManager.HasComponent<LandfillResetApproval>(site))
            {
                var a=EntityManager.GetComponentData<LandfillResetApproval>(site);
                var job=EntityManager.GetComponentData<LandfillRegradeWork>(site);
                var durations=string.Join(",",Enumerable.Range(0,5).Select(i=>a.Duration(i)));
                return $"[3,{job.Remaining},{a.RestoreTicks},0,0,0,{a.Stage},{a.Left},{a.AbortLeft},{a.Planners},{a.Engineers},{durations}]";
            }
            var work = pending ? EntityManager.GetComponentData<LandfillRegradeWork>(site) : default;
            if(!pending) blocker=CouncilBlocker(site,project,true,capped,false,preview:true);
            bool original = !pending && blocker.Length==0;
            bool current = original && !capped && !EntityManager.HasBuffer<LandfillCornerFenceHold>(project.Area);
            return $"[{(pending ? work.Original ? 1 : 2 : 0)},{work.Remaining},{RegradeTicks},{(original ? 1 : 0)},{(current ? 1 : 0)},{(capped ? 1 : 0)}]";
        }

        private string CouncilBlocker(Entity site, LandfillPreparationProject project, bool original, bool capped, bool final, bool preview=false)
        {
            if (Mod.CurrentSettings?.AllowLandfillRegrading!=true) return "Enable Allow regrading in Options.";
            if (!final && !m_RegradeJobs.IsEmptyIgnoreFilter) return "Another grade reset is in progress. Wait for it to finish.";
            if (!capped) return RegradeBlocker(site,project,original);
            if (m_Closure.GetPhase(site)!=LandfillLifecyclePhase.Closed) return "The site is no longer closed. Check its current Capping status.";
            if (project.Phase!=PreparationPhase.Ready && project.Phase!=PreparationPhase.Committed) return "The grade was never completed.";
            if (EntityManager.HasComponent<LandfillConversionWork>(site)) return "Finish the active conversion before resetting.";
            if (EntityManager.HasComponent<LandfillConversionState>(site)) return "This landfill has already been converted.";
            var reason=RecordedGradeBlocker(site,project,true);
            return reason.Length!=0 ? reason : m_Surface.CouncilCoverBlocker(site,preview);
        }

        internal string RegradeResult(Entity site) => m_RegradeResultSite == site ? m_RegradeResult : "";

        internal void SetRegradeWork(Entity site, int action)
        {
            if (!m_Closure.IsLandfill(site)) return;
            if(action==4){
                if(!m_RegradeJobs.IsEmptyIgnoreFilter || !TryRead(site,out var project))return;
                var reason=RegradeBlocker(site,project,true);
                if(reason.Length!=0){ReportRegrade(site,reason);return;}
                var grid=World.GetExistingSystemManaged<TerrainSystem>().GetHeightData(waitForPending:true);
                if(!grid.isCreated)return;
                var history=GradeHistory(site);
                double cut=0,fill=0;
                foreach(var cell in EntityManager.GetBuffer<LandfillOutwardGradeCell>(site,true))
                    if(!history.ContainsKey(cell.Pixel)) history[cell.Pixel]=new LandfillGradeHistoryCell{
                        Original=cell.RawBefore,Committed=checked((ushort)(cell.RawBefore+cell.Units))};
                foreach(var cell in history.Values){
                    int delta=cell.Original-cell.Committed;
                    cut+=Math.Max(0,-delta);fill+=Math.Max(0,delta);
                }
                int volume=checked((int)Math.Ceiling(Math.Max(cut,fill)/((double)grid.scale.x*grid.scale.y*grid.scale.z)));
                uint duration=Setting.FastWork ? 2 * CoverStageClock.TicksPerSecond :
                    checked((uint)(120+Math.Ceiling(volume/500d))*CoverStageClock.TicksPerSecond*(uint)LandfillWorkPolicy.CurrentTimeScale);
                EntityManager.AddComponentData(site,new LandfillRestoration{Volume=volume,Duration=duration});
                EntityManager.AddComponentData(site,new LandfillRegradeWork{Original=true,Remaining=duration});
                ReportRegrade(site,"Restoration scheduled. Work proceeds in simulation time.");
                return;
            }
            if (action == 2)
            {
                if(EntityManager.HasComponent<LandfillResetApproval>(site))
                {
                    if(EntityManager.GetComponentData<LandfillResetApproval>(site).AbortLeft>0)
                        StopCouncilReset(site,"Reset aborted. The previous grade and any cover are unchanged.");
                    return;
                }
                if (EntityManager.HasComponent<LandfillRegradeWork>(site))
                {
                    EntityManager.RemoveComponent<LandfillRestoration>(site);
                    EntityManager.RemoveComponent<LandfillRegradeWork>(site);
                    if (m_RegradeSurvey == site) ResetPlatSurvey();
                    m_RegradeSurvey = Entity.Null;
                    ReportRegrade(site, "Regrading cancelled. The previous grade is still in place.");
                }
                return;
            }
            if(action==0 || action==1 || action==3) BeginCouncilReset(site,action!=1,action==3);
        }

        internal void RequestDevelopmentGradeReset(Entity site)
        {
            if (!m_Closure.IsLandfill(site)) return;
            string blocked = ReadDevelopmentGradeResetBlocker(site);
            if (blocked.Length != 0)
            {
                ReportRegrade(site, blocked);
                return;
            }
            if (!StartRegradeSurvey(site))
            {
                ReportRegrade(site, "A fresh obstacle survey could not be started.");
                return;
            }
            EntityManager.AddComponentData(site, new LandfillRegradeWork { Original = true, Remaining = 0 });
            ReportRegrade(site, "Checking the site before restoring the original recorded grade.");
        }

        private bool StartRegradeSurvey(Entity site)
        {
            if (!QueuePlatSurvey(site, regradeCheck: true)) return false;
            m_RegradeSurvey = site;
            m_RegradeSurveyComplete = false;
            m_RegradeRestoreReady = false;
            return true;
        }

        private void AdvanceRegrade(uint elapsed)
        {
            if (m_RegradeJobs.IsEmptyIgnoreFilter) return;
            using var jobs = m_RegradeJobs.ToEntityArray(Allocator.Temp);
            foreach (var site in jobs)
            {
                var work = EntityManager.GetComponentData<LandfillRegradeWork>(site);
                bool player=EntityManager.HasComponent<LandfillResetApproval>(site);
                if(player && AwaitCouncil(site,elapsed,ref work)) continue;
                if (elapsed > 0 && work.Remaining > 0)
                {
                    work.Remaining -= Math.Min(elapsed, work.Remaining);
                    EntityManager.SetComponentData(site, work);
                }
                if (work.Remaining > 0) continue;
                if (work.Original && m_RegradeSurvey != site)
                {
                    if (!StartRegradeSurvey(site) && PlatSurveyProgress == 0)
                    {
                        EntityManager.RemoveComponent<LandfillRestoration>(site);
                        if(player) EntityManager.RemoveComponent<LandfillResetApproval>(site);
                        EntityManager.RemoveComponent<LandfillRegradeWork>(site);
                        ReportRegrade(site, "The original grade needs a fresh obstacle survey. Check the landfill outline and try again.");
                    }
                    continue;
                }
                if (work.Original)
                {
                    if (PlatSurveyProgress > 0) continue;
                    if (m_RegradeSurveyComplete && !m_RegradeRestoreReady)
                    {
                        m_RegradeRestoreReady = true;
                        continue;
                    }
                }
                bool restored=false;
                string result;
                try
                {
                    // Waste processing resumes after the approved removal. Never waive
                    // capacity, outline or ownership checks during restoration.
                    bool uncapped=!player || EntityManager.GetComponentData<LandfillResetApproval>(site).Capped;
                    result = TryRead(site, out var project)
                        ? RegradeBlocker(site, project, work.Original, restoringAfterUncap: uncapped)
                        : "The recorded project is missing.";
                    if (result.Length == 0)
                    {
                        if (work.Original && (!m_RegradeSurveyComplete || m_OutwardSurveyFeatures == null || m_PlatSite != site))
                            result = "A fresh obstacle survey could not be completed.";
                        else if (!m_Surface.NoCompetingTimedDefinitions(Entity.Null, allowActiveSelections: true))
                            result = "Finish the active edit before regrading.";
                        else
                        {
                            ReopenGrade(site, project, work.Original);
                            restored=true;
                            result = work.Original
                                ? "Original recorded grade restored. Conduct a plat survey to design the next grade."
                                : "Current recorded grade retained. Conduct a plat survey to design the next grade.";
                        }
                    }
                }
                catch (InvalidOperationException error) { result = error.Message; }
                EntityManager.RemoveComponent<LandfillRestoration>(site);
                EntityManager.RemoveComponent<LandfillRegradeWork>(site);
                m_RegradeSurvey = Entity.Null;
                if(player)
                {
                    EntityManager.RemoveComponent<LandfillResetApproval>(site);
                    m_Surface.FinishGradeResetStatus(site,result);
                    if(restored && Mod.CurrentSettings!=null)
                    {
                        Mod.CurrentSettings.AllowLandfillRegrading=false;
                        try { Mod.CurrentSettings.ApplyAndSave(); }
                        catch(Exception error) { Mod.log.Warn($"Could not save the one-use regrading option: {error.Message}"); }
                    }
                }
                ReportRegrade(site, result);
            }
        }

        private void ReopenGrade(Entity site, LandfillPreparationProject project, bool original)
        {
            var history = GradeHistory(site);
            // Saves from before history was added still retain the last applied construction cells.
            foreach (var cell in EntityManager.GetBuffer<LandfillOutwardGradeCell>(site, true))
                if (!history.ContainsKey(cell.Pixel))
                    history.Add(cell.Pixel, new LandfillGradeHistoryCell
                    {
                        Pixel = cell.Pixel, Original = cell.RawBefore, Committed = checked((ushort)(cell.RawBefore + cell.Units))
                    });
            var terrainSystem = World.GetExistingSystemManaged<TerrainSystem>();
            var terrain = terrainSystem.GetHeightData(waitForPending: true);
            var cells = history.Values.Select(cell => new LandfillOutwardGradeCell
            {
                Pixel = cell.Pixel, RawBefore = cell.Committed, Units = original ? cell.Original - cell.Committed : 0
            }).ToArray();
            var patches = LandfillOutwardTerrainPatch.Partition(cells);
            foreach (var patchCells in patches)
                _ = new LandfillOutwardTerrainPatch(terrainSystem, terrain, patchCells);
            var owned = new List<Entity>();
            bool rebuildBorder = false;
            double rework = 0;
            try
            {
                if (original)
                {
                    foreach (var cell in cells)
                    {
                        if (cell.Units == 0) continue;
                        float2 point = (float2)cell.Pixel / terrain.scale.xz - terrain.offset.xz;
                        string obstacle = OutwardSurveyConflict(m_OutwardSurveyFeatures, point, math.length(.5f / terrain.scale.xz),reviewSurfaces:false, bankCut:cell.Units > 0);
                        if (obstacle != null) throw new InvalidOperationException($"The original grade now reaches {obstacle}. No terrain was changed.");
                    }
                    rebuildBorder = PrepareRegradeExteriors(site, project.Area, owned);
                    if (cells.Any(cell => cell.Units != 0))
                    {
                        var water = World.GetExistingSystemManaged<WaterSystem>();
                        var attempted = new List<LandfillOutwardGradeCell[]>();
                        try
                        {
                            foreach (var patchCells in patches)
                            {
                                if (patchCells.All(cell => cell.Units == 0)) continue;
                                var patch = new LandfillOutwardTerrainPatch(terrainSystem, terrain, patchCells);
                                attempted.Add(patchCells);
                                UnityEngine.Object.Destroy(patch.Write(terrainSystem, water, graded: true));
                                var raw = LandfillOutwardTerrainPatch.ReadBase(terrainSystem, patch.Min, patch.Size);
                                if (!patchCells.All(cell =>
                                {
                                    int2 local = cell.Pixel - patch.Min;
                                    return raw[local.y * patch.Size.x + local.x] == cell.RawBefore + cell.Units;
                                })) throw new InvalidOperationException("The game did not verify a restored terrain patch.");
                            }
                        }
                        catch
                        {
                            for (int index = attempted.Count - 1; index >= 0; index--)
                            {
                                var undo = new LandfillOutwardTerrainPatch(terrainSystem, terrain, attempted[index], restore: true);
                                UnityEngine.Object.Destroy(undo.Write(terrainSystem, water, graded: false));
                            }
                            throw;
                        }
                    }
                    double cut = cells.Sum(cell => Math.Max(0d, -(double)cell.Units));
                    double fill = cells.Sum(cell => Math.Max(0d, cell.Units));
                    rework = Math.Max(cut, fill) / ((double)terrain.scale.x * terrain.scale.y * terrain.scale.z) * 4d;
                    foreach (Entity entity in owned) EntityManager.AddComponent<Deleted>(entity);
                    if (EntityManager.HasBuffer<LandfillCornerFenceHold>(project.Area))
                        EntityManager.RemoveComponent<LandfillCornerFenceHold>(project.Area);
                    // Ask the native area system to recreate editable border lanes.
                    Mod.log.Info($"RESET_NATIVE_BORDER area={project.Area} regenerate={rebuildBorder} retired={owned.Count}");
                    if (rebuildBorder && !EntityManager.HasComponent<Updated>(project.Area))
                        EntityManager.AddComponent<Updated>(project.Area);
                }
            }
            catch
            {
                Mod.log.Warn($"RESET_INTERRUPTED area={project.Area} nativeBorder={rebuildBorder}");
                throw;
            }
            var retained = history.Values.Select(cell =>
            {
                if (original) cell.Committed = cell.Original;
                return cell;
            }).ToArray();
            LandfillClearedPlant.Apply(EntityManager, site, true);
            SaveGradeHistory(site, retained);
            m_Surface.ClearGradeResetStatus(site);
            if (EntityManager.HasComponent<LandfillPreparationDraft>(site)) EntityManager.RemoveComponent<LandfillPreparationDraft>(site);
            if (EntityManager.HasBuffer<LandfillGradingMound>(site)) EntityManager.RemoveComponent<LandfillGradingMound>(site);
            if (EntityManager.HasBuffer<LandfillGradingSubsection>(site)) EntityManager.RemoveComponent<LandfillGradingSubsection>(site);
            if (EntityManager.HasBuffer<LandfillCornerFinish>(site)) EntityManager.RemoveComponent<LandfillCornerFinish>(site);
            if (EntityManager.HasBuffer<LandfillGradingTopsoil>(site)) EntityManager.RemoveComponent<LandfillGradingTopsoil>(site);
            if (EntityManager.HasBuffer<LandfillGradingProfile>(site)) EntityManager.RemoveComponent<LandfillGradingProfile>(site);
            EntityManager.RemoveComponent<LandfillOutwardGradeCell>(site);
            project.Phase = PreparationPhase.Surveyed;
            project.QuotedRevision = 0;
            project.Revision++;
            project.AcceptedReworkEstimate += rework;
            EntityManager.SetComponentData(site, project);
            World.GetExistingSystemManaged<LandfillPlayerOutwardConstruction>()?.ClearResult(site);
            ResetPlatSurvey();
        }

        private bool PrepareRegradeExteriors(Entity site, Entity area, List<Entity> owned)
        {
            using var query = EntityManager.CreateEntityQuery(ComponentType.ReadOnly<LandfillExteriorCover>(),
                ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            using var surfaces = query.ToEntityArray(Allocator.Temp);
            foreach (Entity surface in surfaces)
            {
                if (EntityManager.GetComponentData<LandfillExteriorCover>(surface).Facility != site) continue;
                if (EntityManager.HasComponent<Owner>(surface) || EntityManager.HasComponent<Game.Areas.Storage>(surface))
                    throw new InvalidOperationException("A recorded exterior surface no longer belongs solely to this grade.");
                owned.Add(surface);
            }
            if (!EntityManager.HasBuffer<LandfillCornerFenceHold>(area)) return false;
            Entity areaPrefab = PlatPrefab(area);
            if (!EntityManager.HasComponent<EnclosedAreaData>(areaPrefab))
                throw new InvalidOperationException("The native landfill fence prefab is unavailable.");
            Entity fencePrefab = EntityManager.GetComponentData<EnclosedAreaData>(areaPrefab).m_BorderLanePrefab;
            if (!EntityManager.HasComponent<NetLaneArchetypeData>(fencePrefab))
                throw new InvalidOperationException("The native landfill fence cannot be recreated.");
            var holds = EntityManager.GetBuffer<LandfillCornerFenceHold>(area, true).ToNativeArray(Allocator.Temp);
            using (holds)
            {
                foreach (var hold in holds)
                {
                    int spans = LandfillCornerFenceHold.SameFootprint(hold.Incoming, hold.Outgoing) ? 1 : 2;
                    if (hold.Replacements.Length < spans) throw new InvalidOperationException("The grade's replacement fence record is incomplete.");
                    foreach (var lane in hold.Replacements)
                    {
                        if (!PreparationLive(lane) || PlatOwner(lane) != area || PlatPrefab(lane) != fencePrefab ||
                            !EntityManager.HasComponent<Game.Net.UtilityLane>(lane))
                            throw new InvalidOperationException("A recorded replacement fence span is missing.");
                        owned.Add(lane);
                    }
                }
            }
            // Only the native area update owns regeneration. A second set of
            // temporary lanes would be inserted and retired in the same update.
            return true;
        }

        private void ReportRegrade(Entity site, string result)
        {
            m_RegradeResultSite = site;
            m_RegradeResult = result;
            Mod.log.Info($"LANDFILL REGRADE site={site} {result}");
        }
    }
}
