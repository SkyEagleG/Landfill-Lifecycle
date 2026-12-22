using System;
using System.Collections.Generic;
using System.Linq;
using Colossal.Mathematics;
using Colossal.Serialization.Entities;
using Game;
using Game.Areas;
using Game.Common;
using Game.Net;
using Game.Pathfind;
using Game.Prefabs;
using Game.Rendering;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;
using Node = Game.Areas.Node;
using UTime = UnityEngine.Time;

namespace LANDFILLLIFECYCLE
{
    [InternalBufferCapacity(0)]
    public struct LandfillGradingWorkSurface : IBufferElementData, ISerializable
    {
        internal Entity Surface;
        public void Serialize<T>(T writer) where T : IWriter => writer.Write(Surface);
        public void Deserialize<T>(T reader) where T : IReader => reader.Read(out Surface);
    }

    [InternalBufferCapacity(0)]
    public struct LandfillClearedPlant : IBufferElementData, ISerializable
    {
        internal Entity Plant;
        public void Serialize<T>(T writer) where T : IWriter => writer.Write(Plant);
        public void Deserialize<T>(T reader) where T : IReader => reader.Read(out Plant);

        internal static void Apply(EntityManager manager, Entity site, bool restore)
        {
            if (!manager.HasBuffer<LandfillClearedPlant>(site)) return;
            using var saved = manager.GetBuffer<LandfillClearedPlant>(site, true).ToNativeArray(Allocator.Temp);
            foreach (var item in saved)
            {
                var plant = item.Plant;
                if (!manager.Exists(plant) || manager.HasComponent<Deleted>(plant) ||
                    manager.HasComponent<Owner>(plant) || manager.HasComponent<Temp>(plant) ||
                    !(manager.HasComponent<Game.Objects.Tree>(plant) || manager.HasComponent<Game.Objects.Plant>(plant)) ||
                    manager.HasComponent<Hidden>(plant) != restore) continue;
                if (restore) manager.RemoveComponent<Hidden>(plant);
                else manager.AddComponent<Hidden>(plant);
                manager.AddComponent<BatchesUpdated>(plant);
            }
            if (restore) manager.RemoveComponent<LandfillClearedPlant>(site);
        }
    }

    [InternalBufferCapacity(0)]
    public struct LandfillGradingWorkFence : IBufferElementData, ISerializable
    {
        internal Entity Lane;
        public void Serialize<T>(T writer) where T : IWriter => writer.Write(Lane);
        public void Deserialize<T>(T reader) where T : IReader => reader.Read(out Lane);
    }

    // Keep the stock entity and owner intact until commit. LaneHiddenSystem removes
    // Hidden on visible owners, whereas both native lane render paths read CutRange.
    public struct LandfillWorkClip : IComponentData, ISerializable
    {
        public bool HadBuffer;
        public void Serialize<T>(T writer) where T : IWriter => writer.Write(HadBuffer);
        public void Deserialize<T>(T reader) where T : IReader => reader.Read(out HadBuffer);
    }

    public struct LandfillOutwardConstructionWork : IComponentData, ISerializable
    {
        internal uint RemainingTicks;
        internal Entity Surface;
        internal bool TerrainPending;

        public void Serialize<T>(T writer) where T : IWriter
        {
            writer.Write(RemainingTicks);
            writer.Write(Surface);
            writer.Write(TerrainPending);
        }

        public void Deserialize<T>(T reader) where T : IReader
        {
            reader.Read(out RemainingTicks);
            reader.Read(out Surface);
            reader.Read(out TerrainPending);
        }
    }

    public struct LandfillTerrainPatchJournal : IComponentData, ISerializable
    {
        internal int Attempted;

        public void Serialize<T>(T writer) where T : IWriter => writer.Write(Attempted);
        public void Deserialize<T>(T reader) where T : IReader => reader.Read(out Attempted);
    }

    public sealed partial class LandfillPlayerOutwardConstruction : GameSystemBase
    {
        // Saves made after construction starts retain the original terrain and the
        // staged entity references. Reload rolls back interrupted work before retry.
        private static uint PreparationTicks(uint seconds) => (Setting.FastWork ? 2u : seconds) * CoverStageClock.TicksPerSecond;
        private static uint ApprovalTicks => PreparationTicks(20);
        private static uint FenceTicks => PreparationTicks(10);
        private static uint SurfaceTicks => PreparationTicks(10);
        private static uint GradeTicks => Setting.FastWork?PreparationTicks(2):
            PreparationTicks(15+36)*(uint)LandfillWorkPolicy.CurrentTimeScale;
        internal static int[] LateSchedule(int grassSeconds)
        {
            int scale=Setting.FastWork?1:LandfillWorkPolicy.CurrentTimeScale;
            var times=Array.ConvertAll(new[]{ApprovalTicks,FenceTicks,SurfaceTicks,PreparationTicks(15),PreparationTicks(36),FenceTicks,PreparationTicks(15),SurfaceTicks},
                t=>scale*(int)(t/CoverStageClock.TicksPerSecond));
            times[4]=times[7]=grassSeconds;
            return times;
        }
        private enum Step { Wait, Survey, OpenFence, SurfaceWait, ClearSelection, Preview, Surface, GradeWait, ReadTerrain, Terrain, CloseFence, CheckFenceGrade, VerifyRollback, Recover }
        private LandfillPreparationSystem m_Preparation;
        private LandfillClosureSystem m_Closure;
        private LandfillSurfacePrototype m_Surface;
        private readonly HashSet<Entity> m_ShoulderChildren = new HashSet<Entity>();
        private readonly HashSet<Entity> m_ShoulderLinks = new HashSet<Entity>();
        private Entity m_ShoulderRoot;
        private int m_ShoulderStable;
        private SimulationSystem m_Simulation;
        private TerrainSystem m_Terrain;
        private WaterSystem m_Water;
        private ToolSystem m_Tools;
        private LandfillSurfaceTool m_Tool;
        private EntityQuery m_FenceSelections, m_Plants, m_ClearedSites, m_Work, m_Previews, m_Verdicts;
        private Entity m_Site, m_Definition, m_SurfacePrefab, m_ResultSite;
        private LandfillCornerFinish m_Finish;
        private int m_SurfaceIndex;
        private Texture2D m_Texture;
        private LandfillOutwardTerrainPatch m_AppliedPatch;
        private Step m_Step;
        private Dictionary<Entity,string> m_Clearance;
        private bool m_ClearanceApproved;
        private Entity[] m_ReviewedPlants;
        private bool m_SurfacesCleared;
        private int m_ClearanceRevision;
        private bool CanClearSurface(Entity entity)
        {
            if (!Alive(entity) || EntityManager.HasComponent<Temp>(entity) ||
                m_Surface.SurfaceRemovalBlock(entity)!=null || !EntityManager.HasBuffer<Node>(entity)) return false;
            var nodes = EntityManager.GetBuffer<Node>(entity,true);
            if(nodes.Length<3) return false;
            if (m_Preparation.CapConflict(m_Site,entity)) return true;
            if (!EntityManager.HasComponent<Game.Areas.Surface>(entity) ||
                EntityManager.HasComponent<Game.Common.Native>(entity)) return false;
            if (!EntityManager.HasBuffer<LandfillCornerFinish>(m_Site)) return false;
            foreach(var piece in EntityManager.GetBuffer<LandfillCornerFinish>(m_Site,true))
            {
                var ring=new List<float2>();
                foreach(var p in piece.Surface) ring.Add(p);
                if(ring.Count<3) continue;
                bool inside=true;
                foreach(var n in nodes) if(!LandfillOutwardCornerGrade.InsideRing(ring,n.m_Position.xz)){inside=false;break;}
                if(inside) return true;
            }
            return false;
        }
        internal string BoundaryPrompt(Entity site)
        {
            if (site!=m_Site || m_Clearance==null || m_ClearanceApproved) return "";
            return m_ClearanceRevision+"|"+(m_Clearance.Keys.All(CanClearSurface)?"1":"0")+"|"+
                (m_ReviewedPlants?.Length ?? 0)+"|"+string.Join("|",m_Clearance.Values);
        }
        internal void AnswerBoundary(Entity site,int id)
        {
            if(site!=m_Site || m_Clearance==null || m_ClearanceApproved || Math.Abs((long)id)!=m_ClearanceRevision) return;
            if(id<0){ Cancel("Site clearing cancelled. Existing features kept."); return; }
            if(!m_Clearance.Keys.All(CanClearSurface)) return;
            m_ClearanceApproved=true;
            m_LastFrame=m_Simulation.frameIndex;
            m_Step=Step.Wait;
        }
        private uint m_LastFrame;
        private float m_Deadline;
        private float m_PreviousSimulationSpeed;
        private bool m_WritingGround;
        private string m_Result = "";
        private string m_RollbackReason = "";
        private bool m_RollbackWasFailure;
        private (int Location, LandfillOutwardGradeCell[] Cells)[] m_GradeBatches;
        private int m_GradeBatch, m_PatchIndex, m_AttemptedPatches;
        private LandfillOutwardGradeCell[][] m_Patches;
        private AsyncGPUReadbackRequest? m_PatchRead;
        private bool m_RollbackPreflight, m_RollbackWritePending;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Preparation = World.GetOrCreateSystemManaged<LandfillPreparationSystem>();
            m_Closure = World.GetOrCreateSystemManaged<LandfillClosureSystem>();
            m_Surface = World.GetOrCreateSystemManaged<LandfillSurfacePrototype>();
            m_Simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            m_Terrain = World.GetOrCreateSystemManaged<TerrainSystem>();
            m_Water = World.GetOrCreateSystemManaged<WaterSystem>();
            m_Tools = World.GetOrCreateSystemManaged<ToolSystem>();
            m_Tool = World.GetOrCreateSystemManaged<LandfillSurfaceTool>();
            m_FenceSelections = GetEntityQuery(ComponentType.ReadOnly<Game.Net.AreaLane>(), ComponentType.ReadOnly<Game.Net.SecondaryLane>(),
                ComponentType.ReadOnly<Game.Net.UtilityLane>(), ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Owner>(),
                ComponentType.ReadOnly<Curve>(), ComponentType.ReadOnly<PrefabRef>(), ComponentType.Exclude<Deleted>(),
                ComponentType.Exclude<Hidden>(), ComponentType.Exclude<Game.Net.ConnectionLane>());
            m_Plants = GetEntityQuery(new EntityQueryDesc {
                All = new[] { ComponentType.ReadOnly<Game.Objects.Transform>() },
                Any = new[] { ComponentType.ReadOnly<Game.Objects.Tree>(), ComponentType.ReadOnly<Game.Objects.Plant>() },
                None = new[] { ComponentType.ReadOnly<Owner>(), ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Deleted>(),
                    ComponentType.ReadOnly<Game.Buildings.Building>() }
            });
            m_ClearedSites = GetEntityQuery(ComponentType.ReadOnly<LandfillClearedPlant>(), ComponentType.Exclude<Deleted>());
            m_Work = GetEntityQuery(ComponentType.ReadOnly<LandfillOutwardConstructionWork>(), ComponentType.Exclude<Deleted>());
            m_Previews = GetEntityQuery(ComponentType.ReadOnly<Temp>(), ComponentType.Exclude<Deleted>());
            m_Verdicts = GetEntityQuery(new EntityQueryDesc
            {
                Any = new[] { ComponentType.ReadOnly<Error>(), ComponentType.ReadOnly<Warning>(), ComponentType.ReadOnly<Override>() },
                None = new[] { ComponentType.ReadOnly<Deleted>() }
            });
        }

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            m_Site = m_Definition = m_ResultSite = Entity.Null;
            m_Clearance=null; m_ClearanceApproved=false;
            m_Result = "";
            m_Step = Step.Wait;
            m_GradeBatches = null;
            m_GradeBatch = m_PatchIndex = m_AttemptedPatches = 0;
            m_Patches = null;
            m_PatchRead = null;
            ReleaseTexture();
        }

        protected override void OnDestroy()
        {
            ReleaseTexture();
            base.OnDestroy();
        }

        internal bool CanBegin(Entity site) => m_Work.IsEmptyIgnoreFilter && m_Surface.CappingSlotAvailable &&
            m_Preparation.PlayerOutwardCellCount(site) > 0 && m_Preparation.TryRead(site, out var project) &&
            project.Phase == PreparationPhase.Surveyed && !project.CoverQueued && !m_Surface.HasCappingPlan(site) &&
            m_Closure.GetPhase(site) == LandfillLifecyclePhase.Operating;

        internal string Begin(Entity site)
        {
            if (!CanBegin(site)) return "Finish the current preparation or cover operation first.";
            string validation = m_Preparation.ValidateGradingSurveyForCover(site);
            if (validation.Length != 0) return validation;
            if (World.GetExistingSystemManaged<LandfillProcessingPrototype>()?.QueryReady() != true ||
                World.GetExistingSystemManaged<LandfillTransferProtection>()?.QueryReady() != true)
                return "The landfill’s processing and transfer hold is unavailable.";
            EntityManager.AddComponentData(site, new LandfillOutwardConstructionWork
            {
                RemainingTicks = ApprovalTicks
            });
            m_ResultSite = Entity.Null;
            return m_Preparation.HasInteriorGrade(site) ? "Inward Pre-capping scheduled." :
                m_Preparation.MixedShoulderEdge(site) >= 0 || m_Preparation.HasIndependentShoulders(site)
                    ? "Shoulder Pre-capping scheduled." : "Outward Pre-capping scheduled.";
        }

        internal string Status(Entity site)
        {
            if (site == Entity.Null) return "";
            if (site == m_ResultSite) return m_Result;
            if (!EntityManager.HasComponent<LandfillOutwardConstructionWork>(site)) return "";
            return m_Step switch
            {
                Step.Wait => $"Site modification approval. {(EntityManager.GetComponentData<LandfillOutwardConstructionWork>(site).RemainingTicks + 59) / 60} seconds remaining.",
                Step.Survey => "Engineers are validating the saved grading footprint.",
                Step.OpenFence => "Preparing to open the affected stock fence sections.",
                Step.SurfaceWait => "Preparing to place the next exterior surface.",
                Step.GradeWait => $"Preparing to grade {OperationLabel(m_GradeBatches[m_GradeBatch].Location)}.",
                Step.ReadTerrain or Step.Terrain => $"Grading {OperationLabel(m_GradeBatches[m_GradeBatch].Location)}, terrain patch {m_PatchIndex + 1} of {m_Patches.Length}.",
                Step.VerifyRollback => $"Checking rollback terrain patch {m_PatchIndex + 1} of {m_Patches.Length}.",
                Step.CloseFence => "Preparing to install the replacement fence on the verified terrain.",
                _ => "Placing the outward dirt surface through the game’s area tool."
            };
        }

        internal void ClearResult(Entity site)
        {
            if (m_ResultSite != site) return;
            m_ResultSite = Entity.Null;
            m_Result = "";
        }

        internal string WorkTimers(Entity site)
        {
            if (site == Entity.Null || m_Preparation.PlayerOutwardCellCount(site) == 0) return "";
            int phase;
            uint duration = ApprovalTicks;
            uint remaining = 0;
            int placed = 0;
            if (EntityManager.HasComponent<LandfillOutwardConstructionWork>(site))
            {
                var work = EntityManager.GetComponentData<LandfillOutwardConstructionWork>(site);
                remaining = work.RemainingTicks;
                phase = site != m_Site ? 0 : m_Step switch
                {
                    Step.Wait => 0,
                    Step.Survey => 1,
                    Step.OpenFence => 7,
                    Step.GradeWait or Step.ReadTerrain or Step.Terrain => 3,
                    Step.CloseFence or Step.CheckFenceGrade => 8,
                    Step.Recover => 5,
                    Step.VerifyRollback => 6,
                    _ => 2
                };
                duration = phase == 2 ? SurfaceTicks : phase == 3 ? GradeTicks :
                    phase == 7 || phase == 8 ? FenceTicks : ApprovalTicks;
                if (phase == 2 && m_Step != Step.SurfaceWait || m_Step is Step.ReadTerrain or Step.Terrain) remaining = 0;
                if (site == m_Site) placed = m_SurfaceIndex;
            }
            else if (m_Preparation.TryRead(site, out var project) &&
                (project.Phase == PreparationPhase.Ready || project.Phase == PreparationPhase.Committed) &&
                m_Closure.GetPhase(site) != LandfillLifecyclePhase.Operating)
            {
                phase = 4;
                placed = int.MaxValue;
            }
            else phase = -1;

            int dirt = 0, waste = 0, dirtDone = 0, wasteDone = 0;
            if (EntityManager.HasBuffer<LandfillCornerFinish>(site))
            {
                var finish = EntityManager.GetBuffer<LandfillCornerFinish>(site, true);
                for (int i = 0; i < finish.Length; i++)
                {
                    if (finish[i].Dirt)
                    {
                        dirt++;
                        if (i < placed) dirtDone++;
                    }
                    else
                    {
                        waste++;
                        if (i < placed) wasteDone++;
                    }
                }
            }
            string operations = site == m_Site && m_GradeBatches != null
                ? string.Join(",", m_GradeBatches.Select(batch => batch.Location)) : "";
            if (phase == 4 && EntityManager.HasBuffer<LandfillGradingOperation>(site))
            {
                var locations = new HashSet<int>();
                foreach (var operation in EntityManager.GetBuffer<LandfillGradingOperation>(site, true))
                    locations.Add(operation.Location);
                int edges = EntityManager.GetBuffer<LandfillPreparationOutline>(site, true).Length;
                operations = string.Join(",", locations.OrderBy(location => GradeSequence(location, edges)));
            }
            bool checkingPatches = site == m_Site && m_Patches != null &&
                m_Step is Step.ReadTerrain or Step.Terrain or Step.VerifyRollback or Step.CheckFenceGrade;
            int patchCount = checkingPatches ? m_Patches.Length : 0;
            int patchDone = checkingPatches ? m_PatchIndex : 0;
            if (phase == 6)
            {
                patchDone += m_RollbackPreflight ? 0 : patchCount;
                patchCount *= 2;
            }
            // Derive both displays from the simulation countdown. Delivery never edits terrain.
            uint order=duration<=2*CoverStageClock.TicksPerSecond?duration/2:duration*15/51;
            uint application=duration-order;
            uint tail=duration<=2*CoverStageClock.TicksPerSecond?order/2:Math.Max(1u,order/3);
            int delivery=LandfillSurfacePrototype.CapDeliveryPercent(
                remaining>application?remaining-application+tail:tail-Math.Min(tail,application-remaining),tail);
            return $"[{phase},{remaining},{duration},{wasteDone},{waste},{dirtDone},{dirt},{m_GradeBatch},[{operations}],{patchDone},{patchCount},{delivery},{application}]";
        }

        internal string Abort(Entity site)
        {
            if (!EntityManager.HasComponent<LandfillOutwardConstructionWork>(site)) return "";
            if (m_Site == Entity.Null) m_Site = site;
            if (site != m_Site) return "Select the active grading project.";
            if (m_Step is Step.CloseFence or Step.CheckFenceGrade)
                return "Grading is complete. Wait for fence verification before requesting restoration.";
            return Cancel("Grading Pre-capping aborted.");
        }

        internal bool CanRetryRollback(Entity site) => site != Entity.Null && site == m_Site &&
            m_Step == Step.Recover && EntityManager.HasComponent<LandfillOutwardConstructionWork>(site);

        internal string RetryRollback(Entity site) => CanRetryRollback(site)
            ? Cancel("Grading rollback finished. The approved plan is available to retry.")
            : "This landfill has no interrupted grading rollback.";

        private double m_NextHoldCheck;
        private Entity m_CheckArea;
        private double m_CheckAt;
        private int2[] m_CheckPixels;
        private void InspectFinalGrade()
        {
            var area=m_CheckArea;
            m_CheckArea=Entity.Null;
            var pixels=m_CheckPixels;
            m_CheckPixels=null;
            if(!Alive(area) || !EntityManager.HasBuffer<LandfillCornerFenceHold>(area)) return;
            var terrain=m_Terrain.GetHeightData(waitForPending:true);
            float Ground(float2 p)=>TerrainUtils.SampleHeight(ref terrain,new float3(p.x,0,p.y));
            float Level(int2 k)=>Ground((float2)k/terrain.scale.xz-terrain.offset.xz);
            var seen=new HashSet<int2>();
            var lows=new List<(float depth,int2 pixel)>();
            foreach(var pixel in pixels)
            for(int z=-1;z<=1;z++)
            for(int x=-1;x<=1;x++)
            {
                var k=pixel+new int2(x,z);
                if(!seen.Add(k) || math.any(k<3) || math.any(k>=terrain.resolution.xz-3)) continue;
                float h=Level(k), rim=float.PositiveInfinity;
                for(int j=-1;j<=1;j++)
                for(int i=-1;i<=1;i++)
                    if(i!=0 || j!=0) rim=math.min(rim,Level(k+new int2(i,j)*2));
                if(rim>h+.1f) lows.Add((rim-h,k));
            }
            Mod.log.Info($"FINISHED_BANK area={area} samples={seen.Count} lows={lows.Count}");
            var written=new HashSet<int2>(pixels);
            foreach(var low in lows.OrderByDescending(v=>v.depth).Take(20))
            {
                var p=(float2)low.pixel/terrain.scale.xz-terrain.offset.xz;
                Mod.log.Info($"BANK_LOW x={p.x:F2} z={p.y:F2} y={Level(low.pixel):F3} depth={low.depth:F3} graded={written.Contains(low.pixel)}");
            }
            foreach(var hold in EntityManager.GetBuffer<LandfillCornerFenceHold>(area,true))
            {
                float burial=0,air=0,side=0,near=0;
                float2 highAt=default,airAt=default;
                int count=0;
                foreach(var lane in hold.Replacements)
                {
                    if(!Alive(lane) || !EntityManager.HasComponent<Curve>(lane)) continue;
                    var c=EntityManager.GetComponentData<Curve>(lane).m_Bezier;
                    var direction=math.normalizesafe(c.d.xz-c.a.xz);
                    var cross=new float2(direction.y,-direction.x)*.25f;
                    for(int i=0;i<=12;i++)
                    {
                        var point=MathUtils.Position(c,i/12f);
                        float center=Ground(point.xz)-point.y;
                        burial=math.max(burial,center);
                        if(-center>air){air=-center;airAt=point.xz;}
                        float uphill=math.max(Ground(point.xz+cross),Ground(point.xz-cross))-point.y;
                        if(uphill>side){side=uphill;highAt=point.xz;}
                        near=math.max(near,math.max(Ground(point.xz+cross*.2f),Ground(point.xz-cross*.2f))-point.y);
                    }
                    count++;
                }
                Mod.log.Info($"FINISHED_FENCE spans={count} buried={burial:F3} air={air:F3} uphill={side:F3}");
                Mod.log.Info($"FENCE_CONTACT side5cm={near:F3} worstAirAt={airAt} worstSide25cmAt={highAt}");
            }
        }
        protected override void OnUpdate()
        {
            if(m_CheckArea!=Entity.Null && UTime.realtimeSinceStartupAsDouble>=m_CheckAt)
            {
                try { InspectFinalGrade(); }
                catch(Exception error) { Mod.log.Info($"Finished grade inspection skipped: {error.Message}"); }
            }
            if (UTime.realtimeSinceStartupAsDouble >= m_NextHoldCheck)
            {
                m_NextHoldCheck = UTime.realtimeSinceStartupAsDouble + 1;
                if (!m_ClearedSites.IsEmptyIgnoreFilter)
                {
                    using var cleared = m_ClearedSites.ToEntityArray(Allocator.Temp);
                    foreach (var site in cleared) LandfillClearedPlant.Apply(EntityManager, site, false);
                }
                if (m_Site != Entity.Null && EntityManager.HasBuffer<LandfillGradingWorkFence>(m_Site))
                {
                    var lanes = EntityManager.GetBuffer<LandfillGradingWorkFence>(m_Site,true).ToNativeArray(Allocator.Temp);
                    foreach (var workLane in lanes)
                        if (Alive(workLane.Lane) && EntityManager.HasComponent<LandfillWorkClip>(workLane.Lane))
                            ClipStock(workLane.Lane);
                        else if (Alive(workLane.Lane) && !EntityManager.HasComponent<Hidden>(workLane.Lane))
                        {
                            EntityManager.AddComponent<Hidden>(workLane.Lane);
                            EntityManager.AddComponent<BatchesUpdated>(workLane.Lane);
                        }
                    lanes.Dispose();
                }
            }
            if (m_Site == Entity.Null)
            {
                if (m_Work.IsEmptyIgnoreFilter) return;
                using var sites = m_Work.ToEntityArray(Allocator.Temp);
                m_Site = sites[0];
                m_ReviewedPlants=null;
                m_SurfacesCleared=false;
                m_LastFrame = m_Simulation.frameIndex;
                var restored = EntityManager.GetComponentData<LandfillOutwardConstructionWork>(m_Site);
                if (restored.Surface != Entity.Null || restored.TerrainPending || EntityManager.HasBuffer<LandfillGradingWorkSurface>(m_Site) ||
                    EntityManager.HasBuffer<LandfillGradingWorkFence>(m_Site))
                {
                    Cancel("Interrupted grading work was restored to its starting state. In Pre-capping, select Confirm grading plan again, then Begin pre-capping.");
                    return;
                }
            }
            try
            {
                if (!Alive(m_Site) || !EntityManager.HasComponent<LandfillOutwardConstructionWork>(m_Site))
                {
                    Clear();
                    return;
                }
                var work = EntityManager.GetComponentData<LandfillOutwardConstructionWork>(m_Site);
                if (EntityManager.HasBuffer<LandfillGradingWorkFence>(m_Site)) HideWorkSelections();
                switch (m_Step)
                {
                    case Step.Recover:
                        return;
                    case Step.VerifyRollback:
                        AdvanceRollback();
                        return;
                    case Step.Wait:
                        // Survey before starting the approval clock. Recheck the exact
                        // approved entities after the clock, before any demolition.
                        if ((m_ClearanceApproved || m_Preparation.HasInteriorGrade(m_Site)) && !Countdown(ref work)) return;
                        if (m_Preparation.PlatSurveyProgress > 0 || !m_Surface.CappingSlotAvailable) return;
                        CheckSite();
                        Require(m_Preparation.QueuePlatSurvey(m_Site, review: true),
                            "The fresh engineering survey could not start.");
                        m_Deadline = UTime.realtimeSinceStartup + 30f;
                        m_Step = Step.Survey;
                        return;
                    case Step.Survey:
                        if (m_Preparation.PlatSurveyProgress > 0) return;
                        CheckSite();
                        string review = m_Preparation.ReadPlatReview(m_Site);
                        Require(review != null && review.Length == 0, review ?? "The engineering survey did not complete.");
                        if (!m_Preparation.HasInteriorGrade(m_Site) || m_Preparation.BoundaryReview(m_Site).Count != 0)
                        {
                            if(m_Clearance!=null && !m_ClearanceApproved) return;
                            var targets=m_Preparation.BoundaryReview(m_Site);
                            if(!m_ClearanceApproved)
                            {
                                m_ReviewedPlants=m_Preparation.HasInteriorGrade(m_Site) ? Array.Empty<Entity>() : ReadExteriorPlants();
                                m_Clearance=targets;
                                m_ClearanceRevision++;
                                Mod.log.Info($"BOUNDARY_REVIEW site={m_Site} plants={m_ReviewedPlants.Length} features={targets.Count}");
                                return;
                            }
                            Require(m_Clearance!=null && targets.Count==m_Clearance.Count &&
                                targets.All(t=>m_Clearance.TryGetValue(t.Key,out var label) && label==t.Value && CanClearSurface(t.Key)),
                                "The clearing list changed. Begin Pre-capping again to review the new list.");
                            if(targets.Count!=0)
                            {
                                Require(!m_SurfacesCleared, "A cleared surface returned. Review the site before retrying.");
                                if (!m_Preparation.HasInteriorGrade(m_Site)) VerifyReviewedPlants();
                                Require(m_Tools.activeTool is DefaultToolSystem && m_Surface.NoCompetingTimedDefinitions(Entity.Null,true),
                                    "Finish the current edit before clearing surfaces.");
                                foreach(var entity in targets.Keys) EntityManager.AddComponent<Deleted>(entity);
                                Mod.log.Info($"BOUNDARY_CLEAR approved surfaces={targets.Count} site={m_Site}");
                                m_Clearance.Clear(); m_SurfacesCleared=true; m_Step=Step.Wait;
                                work.RemainingTicks=CoverStageClock.TicksPerSecond;
                                EntityManager.SetComponentData(m_Site,work);
                                m_LastFrame=m_Simulation.frameIndex;
                                return;
                            }
                        }
                        if (!(m_Tools.activeTool is DefaultToolSystem) ||
                            !m_Surface.NoCompetingTimedDefinitions(Entity.Null, allowActiveSelections: true))
                        {
                            Require(UTime.realtimeSinceStartup < m_Deadline,
                                "Finish the active edit before grading the landfill.");
                            return;
                        }
                        PrepareGradeBatches();
                        if (m_Preparation.HasInteriorGrade(m_Site))
                        {
                            SetCountdown(ref work, Step.GradeWait, GradeTicks);
                            return;
                        }
                        m_SurfaceIndex = 0;
                        if (!StockAvailable()) return;
                        ClearExteriorPlants();
                        SetCountdown(ref work, Step.OpenFence, FenceTicks);
                        return;
                    case Step.OpenFence:
                        if (!Countdown(ref work)) return;
                        CheckSite();
                        if (m_BulldozedPlants != null)
                        {
                            int live = m_BulldozedPlants.Count(p => EntityManager.Exists(p) && !EntityManager.HasComponent<Deleted>(p));
                            Mod.log.Info($"PLANT_CHECK submitted={m_BulldozedPlants.Length} live={live}");
                            Require(live == 0, "Some landscaping remains. Retry clearing before fence work.");
                            m_BulldozedPlants = null;
                        }
                        if (!StockAvailable()) return;
                        HideStockFence();
                        SetCountdown(ref work, Step.SurfaceWait, SurfaceTicks);
                        return;
                    case Step.SurfaceWait:
                        if (!Countdown(ref work)) return;
                        CheckSite();
                        if (!ReadyForTimedWrite()) return;
                        SelectFinish();
                        NormalizeDirtOutline();
                        PauseForWrite();
                        World.GetExistingSystemManaged<LandfillLifecycleUISystem>()?.KeepTimedManagementSite(m_Site);
                        m_Tools.selected = Entity.Null;
                        m_Tools.activeTool = m_Tool;
                        m_Deadline = UTime.realtimeSinceStartup + 15f;
                        m_Step = Step.ClearSelection;
                        return;
                    case Step.ClearSelection:
                        CheckTool();
                        if (!m_Surface.NoCompetingTimedDefinitions(Entity.Null, allowActiveSelections: true))
                            throw new InvalidOperationException("A pending edit conflicts with the outward surface.");
                        if (!m_Previews.IsEmptyIgnoreFilter)
                        {
                            const TempFlags selection = TempFlags.Select | TempFlags.Parent | TempFlags.SubDetail |
                                TempFlags.Essential | TempFlags.IsLast | TempFlags.Hidden;
                            using var previews = m_Previews.ToComponentDataArray<Temp>(Allocator.Temp);
                            foreach (var preview in previews)
                                Require(preview.m_Original != Entity.Null && (preview.m_Flags & ~selection) == 0,
                                    "Finish the active editing preview before starting outward preparation.");
                            m_Tool.Next = ApplyMode.Clear;
                            return;
                        }
                        if (!m_Surface.NoCompetingTimedDefinitions(Entity.Null, allowActiveSelections: false)) return;
                        m_ShoulderStable = 0;
                        m_ShoulderRoot = Entity.Null;
                        m_ShoulderChildren.Clear();
                        EmitSurface();
                        return;
                    case Step.Preview:
                        CheckTool();
                        using (var previews = m_Previews.ToEntityArray(Allocator.Temp))
                        {
                            if (previews.Length == 0) { m_ShoulderStable = 0; return; }
                            string issue = IdentifyShoulder(previews, out Entity shoulder);
                            if (issue != null)
                            {
                                Mod.log.Info($"SURFACE_CHECK reason={issue}");
                                Mod.log.Info($"SURFACE_REJECT site={m_Site} index={m_SurfaceIndex} node={m_Finish.Node} expectedPrefab={m_SurfacePrefab} expectedNodes={m_Finish.Surface.Length} expectedLayer=Above previews={previews.Length}");
                                for (int i = 0; i < math.min(12, previews.Length); i++)
                                {
                                    LogSurfacePreview(previews[i]);
                                    var icon = previews[i];
                                    if (EntityManager.HasComponent<Game.Notifications.Icon>(icon) &&
                                        EntityManager.HasComponent<PrefabRef>(icon) && EntityManager.HasComponent<Owner>(icon) &&
                                        EntityManager.GetComponentData<Owner>(icon).m_Owner == shoulder &&
                                        World.GetExistingSystemManaged<PrefabSystem>().TryGetPrefab<PrefabBase>(
                                            EntityManager.GetComponentData<PrefabRef>(icon).m_Prefab, out var asset) &&
                                        asset.name == "Invalid Shape")
                                        throw new InvalidOperationException($"Cities rejected the shoulder shape on Edge {m_Finish.Node+1}. Adjust the section ends and confirm the plan again.");
                                }
                                throw new InvalidOperationException("Cities could not verify the planned shoulder and its attachments. Close other tools and retry. If it repeats, review the survey.");
                            }
                            if (m_ShoulderRoot != shoulder || !m_ShoulderChildren.SetEquals(m_ShoulderLinks))
                            {
                                m_ShoulderRoot = shoulder;
                                m_ShoulderChildren.Clear();
                                m_ShoulderChildren.UnionWith(m_ShoulderLinks);
                                m_ShoulderStable = 0;
                            }
                            if (++m_ShoulderStable < 5) return;
                            Require(m_Verdicts.IsEmptyIgnoreFilter && m_Tool.NativeAllowApply,
                                "The native area tool rejected the outward surface. Check the site and try again.");
                            Mod.log.Info($"SHOULDER_VERIFIED site={m_Site} index={m_SurfaceIndex} surface={shoulder} children={m_ShoulderChildren.Count}");
                            work.Surface = shoulder;
                            EntityManager.SetComponentData(m_Site, work);
                            m_Tool.Next = ApplyMode.Apply;
                        }
                        m_Step = Step.Surface;
                        return;
                    case Step.Surface:
                        CheckTool();
                        Require(Alive(work.Surface), "The outward surface did not commit.");
                        if (EntityManager.HasComponent<Temp>(work.Surface)) return;
                        Require(MatchesSurface(work.Surface), "The committed surface does not match the approved outline.");
                        m_ShoulderLinks.Clear();
                        Require(m_Surface.TryReadCoverLinks(work.Surface, m_ShoulderLinks) && m_ShoulderChildren.SetEquals(m_ShoulderLinks),
                            "The shoulder attachments changed during placement.");
                        foreach (var child in m_ShoulderChildren)
                        {
                            Require(Alive(child) && m_Surface.CoverChildProblem(child, work.Surface) == null,
                                "A shoulder attachment changed during placement.");
                            if (EntityManager.HasComponent<Temp>(child)) return;
                        }
                        var placed = EntityManager.HasBuffer<LandfillGradingWorkSurface>(m_Site)
                            ? EntityManager.GetBuffer<LandfillGradingWorkSurface>(m_Site)
                            : EntityManager.AddBuffer<LandfillGradingWorkSurface>(m_Site);
                        placed.Add(new LandfillGradingWorkSurface { Surface = work.Surface });
                        m_SurfaceIndex++;
                        work.Surface = Entity.Null;
                        RetireTool();
                        ResumeAfterWrite();
                        if (m_SurfaceIndex < EntityManager.GetBuffer<LandfillCornerFinish>(m_Site, true).Length)
                        {
                            SetCountdown(ref work, Step.SurfaceWait, SurfaceTicks);
                            return;
                        }
                        SetCountdown(ref work, Step.GradeWait, GradeTicks);
                        return;
                    case Step.GradeWait:
                        if (!Countdown(ref work)) return;
                        CheckSite();
                        if (!ReadyForTimedWrite()) return;
                        PauseForWrite();
                        m_Patches = LandfillOutwardTerrainPatch.Partition(m_GradeBatches[m_GradeBatch].Cells);
                        m_PatchIndex = 0;
                        StartPatch(Step.ReadTerrain);
                        return;
                    case Step.ReadTerrain:
                        CheckSite();
                        RequirePatchTime();
                        if (TryReadPatch(m_Patches[m_PatchIndex], out var baseline))
                            WriteGrade(work, m_Patches[m_PatchIndex], baseline);
                        return;
                    case Step.Terrain:
                        CheckSite();
                        RequirePatchTime();
                        if (!TryReadPatch(m_Patches[m_PatchIndex], out var applied) ||
                            !TerrainMatches(m_Patches[m_PatchIndex], applied, restoring: false)) return;
                        ReleaseTexture();
                        if (++m_PatchIndex < m_Patches.Length)
                        {
                            StartPatch(Step.ReadTerrain);
                            return;
                        }
                        Mod.log.Info($"PLAYER_GRADE_STAGE_VERIFIED site={m_Site} location={m_GradeBatches[m_GradeBatch].Location} cells={m_GradeBatches[m_GradeBatch].Cells.Length} patches={m_Patches.Length}");
                        ResumeAfterWrite();
                        if (++m_GradeBatch < m_GradeBatches.Length)
                        {
                            SetCountdown(ref work, Step.GradeWait, GradeTicks);
                            return;
                        }
                        try { LogUniformSurface(); }
                        catch(Exception ex) { Mod.log.Warn("Uniform spread inspection unavailable: "+ex.Message); }
                        LogReceivingHeights();
                        if (m_Preparation.HasInteriorGrade(m_Site))
                        {
                            Require(m_Preparation.TryRead(m_Site, out var project), "The recorded landfill is unavailable.");
                            Mod.log.Info($"PLAYER_INTERIOR_COMMITTED site={m_Site} cells={ReadCells().Length}");
                            FinishAndCap(project, "Inward");
                        }
                        else SetCountdown(ref work, Step.CloseFence, FenceTicks);
                        return;
                    case Step.CloseFence:
                        if (!Countdown(ref work)) return;
                        CheckSite();
                        m_Patches = LandfillOutwardTerrainPatch.Partition(ReadCells());
                        m_PatchIndex = 0;
                        StartPatch(Step.CheckFenceGrade);
                        return;
                    case Step.CheckFenceGrade:
                        CheckSite();
                        if (!TryReadFencePatch(out var finalGround)) return;
                        Require(TerrainMatches(m_Patches[m_PatchIndex], finalGround, restoring: false),
                            "A terrain edit changed the completed grade before the fence could be installed.");
                        if (++m_PatchIndex < m_Patches.Length)
                        {
                            StartPatch(Step.CheckFenceGrade);
                            return;
                        }
                        Complete();
                        return;
                }
            }
            catch (Exception error)
            {
                if (!(error is InvalidOperationException)) Mod.log.Warn(error.ToString());
                if (m_Step == Step.VerifyRollback)
                {
                    RollbackFailed(m_RollbackReason, error);
                    return;
                }
                Cancel("Grading Pre-capping stopped. " + error.Message, failed: true);
            }
        }

        private void StartPatch(Step step)
        {
            m_FenceRetry = false;
            m_PatchRead = null;
            m_LastPatchMismatch = null;
            m_Deadline = UTime.realtimeSinceStartup + 20f;
            m_Step = step;
        }

        private bool m_FenceRetry;

        // Fence verification is read-only. Never replay a terrain write on timeout.
        private enum FenceRead { Submit, Wait, Consume, Retry, Fail }
        private static FenceRead DecideFenceRead(bool submitted, bool done, bool error, bool expired, bool retried)
        {
            if (!submitted) return FenceRead.Submit;
            if (done && !error) return FenceRead.Consume;
            if (!error && !expired) return FenceRead.Wait;
            return retried ? FenceRead.Fail : FenceRead.Retry;
        }

        private bool TryReadFencePatch(out ushort[] raw)
        {
            raw = null;
            var request = m_PatchRead;
            bool expired = UTime.realtimeSinceStartup >= m_Deadline;
            var action = DecideFenceRead(request.HasValue, request?.done == true,
                request?.hasError == true, expired, m_FenceRetry);
            switch (action)
            {
                case FenceRead.Wait: return false;
                case FenceRead.Fail:
                    RequirePatchTime();
                    throw new InvalidOperationException("The final terrain read failed twice.");
                case FenceRead.Retry:
                    Mod.log.Warn($"GRADE_FENCE_READ_RETRY site={m_Site} patch={m_PatchIndex+1}/{m_Patches.Length} expired={expired}");
                    m_FenceRetry = true;
                    m_PatchRead = null;
                    goto case FenceRead.Submit;
                case FenceRead.Submit:
                    // Start the budget at submission, not on the preceding frame.
                    m_Deadline = UTime.realtimeSinceStartup + 20f;
                    break;
                case FenceRead.Consume:
                    if (expired || m_FenceRetry)
                        Mod.log.Info($"GRADE_FENCE_READ_READY site={m_Site} patch={m_PatchIndex+1}/{m_Patches.Length} late={expired} retried={m_FenceRetry}");
                    break;
            }
            return TryReadPatch(m_Patches[m_PatchIndex], out raw);
        }

        private string m_LastPatchMismatch;
        private void RequirePatchTime()
        {
            if (UTime.realtimeSinceStartup < m_Deadline) return;
            string cause = m_LastPatchMismatch ?? "Cities did not return terrain data in time.";
            Mod.log.Warn($"GRADE_PATCH_TIMEOUT site={m_Site} step={m_Step} batch={m_GradeBatch} patch={m_PatchIndex+1}/{m_Patches.Length} {cause}");
            Require(false, $"Terrain patch {m_PatchIndex+1} of {m_Patches.Length} timed out. {cause}");
        }

        private bool TryReadPatch(LandfillOutwardGradeCell[] cells, out ushort[] raw)
        {
            raw = null;
            var (first, size) = LandfillOutwardTerrainPatch.BoundsOf(cells);
            if (!m_PatchRead.HasValue)
            {
                m_PatchRead = LandfillOutwardTerrainPatch.RequestBase(m_Terrain, first, size);
                return false;
            }
            var request = m_PatchRead.Value;
            if (!request.done && !request.hasError) return false;
            m_PatchRead = null;
            raw = LandfillOutwardTerrainPatch.ReadCompleted(request, size);
            return true;
        }

        private void WriteGrade(LandfillOutwardConstructionWork work, LandfillOutwardGradeCell[] cells, ushort[] baseline)
        {
            var terrain = m_Terrain.GetHeightData(waitForPending: true);
            m_AppliedPatch = new LandfillOutwardTerrainPatch(m_Terrain, terrain, cells, baseline: baseline);
            var journal = new LandfillTerrainPatchJournal { Attempted = ++m_AttemptedPatches };
            if (EntityManager.HasComponent<LandfillTerrainPatchJournal>(m_Site))
                EntityManager.SetComponentData(m_Site, journal);
            else EntityManager.AddComponentData(m_Site, journal);
            work.TerrainPending = true;
            EntityManager.SetComponentData(m_Site, work);
            ReleaseTexture();
            m_Texture = m_AppliedPatch.Write(m_Terrain, m_Water, graded: true);
            RetireTool();
            StartPatch(Step.Terrain);
        }

        private void CheckSite()
        {
            string validation = m_Preparation.ValidateGradingSurveyForCover(m_Site);
            Require(validation.Length == 0, validation);
            Require(m_Closure.GetPhase(m_Site) == LandfillLifecyclePhase.Operating &&
                !m_Surface.HasCappingPlan(m_Site), "The landfill lifecycle changed during preparation.");
            Require(m_Surface.CappingSlotAvailable, "A separate lifecycle operation started.");
        }

        private void CheckTool()
        {
            CheckSite();
            Require(UTime.realtimeSinceStartup < m_Deadline, "The area tool did not place the outward surface in time.");
            Require(m_Tools.activeTool == m_Tool, "Another tool took over the outward surface placement.");
            Require(m_Simulation.selectedSpeed == 0f, "The simulation resumed during the outward surface placement.");
            Require(m_Surface.NoCompetingTimedDefinitions(m_Definition, allowActiveSelections: m_Step == Step.ClearSelection),
                "Another edit competed with the outward area tool.");
        }

        private void EmitSurface()
        {
            var terrain = m_Terrain.GetHeightData(waitForPending: true);
            m_Definition = EntityManager.CreateEntity();
            EntityManager.AddComponentData(m_Definition, new CreationDefinition { m_Prefab = m_SurfacePrefab });
            EntityManager.AddComponentData(m_Definition, new SurfaceLayerData(SurfaceLayer.Above));
            var nodes = EntityManager.AddBuffer<Node>(m_Definition);
            foreach (float2 point in m_Finish.Surface)
            {
                var vertex = new float3(point.x, 0f, point.y);
                vertex.y = TerrainUtils.SampleHeight(ref terrain, vertex);
                Require(math.all(math.isfinite(vertex)), "The proposed surface leaves the native terrain.");
                nodes.Add(new Node(vertex, float.MinValue));
            }
            nodes.Add(nodes[0]);
            EntityManager.AddComponent<Updated>(m_Definition);
            m_Step = Step.Preview;
        }

        private void NormalizeDirtOutline()
        {
            if (!m_Finish.Dirt) return;
            // A fence needs an anchor at the boundary. A surface returning
            // straight past it to the inner lap needs only the lap vertex.
            var ring = m_Finish.Surface;
            int before = ring.Length;
            // Keep the actual fence anchors, omit the tiny inner overlap at
            // angled returns. A separate 25 cm spur can invalidate the polygon.
            var fence = m_Finish.Fence;
            if (ring.Length > 3 && fence.Length >= 2 &&
                math.distance(ring[1], fence[0]) < .02f && math.distance(ring[0], ring[1]) <= .30f &&
                math.dot(math.normalizesafe(ring[0]-ring[1]), math.normalizesafe(ring[2]-ring[1])) > -.9999f)
                ring.RemoveAt(0);
            int last = ring.Length - 1;
            if (last >= 3 && fence.Length >= 2 &&
                math.distance(ring[last-1], fence[fence.Length-1]) < .02f &&
                math.distance(ring[last], ring[last-1]) <= .30f &&
                math.dot(math.normalizesafe(ring[last]-ring[last-1]), math.normalizesafe(ring[last-2]-ring[last-1])) > -.9999f)
                ring.RemoveAt(last);
            for (int i = ring.Length - 2; i >= 1 && ring.Length > 3; i--)
            {
                float2 a = ring[i-1], b = ring[i], c = ring[i+1];
                if (math.min(math.distance(a,b), math.distance(b,c)) > .76f) continue;
                float2 span = c-a;
                float t = math.dot(b-a,span)/math.max(1e-8f,math.lengthsq(span));
                if (t < 0 || t > 1 || math.distance(b,a+t*span) > .002f) continue;
                ring.RemoveAt(i);
            }
            if (before != ring.Length)
            {
                m_Finish.Surface = ring;
                var finishes = EntityManager.GetBuffer<LandfillCornerFinish>(m_Site);
                finishes[m_SurfaceIndex] = m_Finish;
            }
            var points = new List<string>();
            foreach (var p in ring) points.Add($"{p.x:F3},{p.y:F3}");
            Mod.log.Info($"DIRT_OUTLINE edge={m_Finish.Node+1} nodes={before}->{ring.Length} points={string.Join(" ",points)}");
        }

        private void SelectFinish()
        {
            m_Finish = EntityManager.GetBuffer<LandfillCornerFinish>(m_Site, true)[m_SurfaceIndex];
            if (m_Finish.Dirt)
                Require(m_Surface.TryResolveGradingDirt(out m_SurfacePrefab), "The dirt surface prefab is unavailable.");
            else
            {
                var prefabs = World.GetExistingSystemManaged<PrefabSystem>();
                Require(prefabs.TryGetPrefab(new PrefabID(nameof(SurfacePrefab), "Landfill Surface 01"), out var waste),
                    "The landfill waste surface prefab is unavailable.");
                m_SurfacePrefab = prefabs.GetEntity(waste);
            }
        }

        private string IdentifyShoulder(NativeArray<Entity> previews, out Entity root)
        {
            root = Entity.Null;
            if (previews.Length > LandfillSurfacePrototype.MaxCoverChildren + 1) return "too-many-previews";
            foreach (var e in previews)
            {
                if (!LandfillSurfacePrototype.IsNewPreview(EntityManager.GetComponentData<Temp>(e))) return "existing-edit-or-flags";
                if (!MatchesSurface(e)) continue;
                if (root != Entity.Null) return "multiple-matching-surfaces";
                root = e;
            }
            if (root == Entity.Null) return "no-matching-surface";
            m_ShoulderLinks.Clear();
            if (!m_Surface.TryReadCoverLinks(root, m_ShoulderLinks)) return "invalid-links";
            foreach (var e in previews)
            {
                if (e == root) continue;
                string issue = m_Surface.CoverChildProblem(e, root);
                if (issue != null) return issue;
                if (EntityManager.GetComponentData<Temp>(e).m_Cost != 0) return "nonzero-child-cost";
                if (!m_ShoulderLinks.Contains(e)) return "unlinked-child";
            }
            return m_ShoulderLinks.Count == previews.Length - 1 ? null : "unexpected-links";
        }

        private void LogSurfacePreview(Entity e)
        {
            var temp = EntityManager.GetComponentData<Temp>(e);
            var prefab = EntityManager.HasComponent<PrefabRef>(e) ? EntityManager.GetComponentData<PrefabRef>(e).m_Prefab : Entity.Null;
            var prefabs = World.GetExistingSystemManaged<PrefabSystem>();
            string name = prefab != Entity.Null && prefabs.TryGetPrefab<PrefabBase>(prefab, out var asset)
                ? asset.GetType().FullName + "/" + asset.name : "unknown";
            using (var types = EntityManager.GetComponentTypes(e, Allocator.Temp))
            {
                var names = new List<string>();
                foreach (var type in types) names.Add(type.GetManagedType()?.FullName ?? type.ToString());
                Mod.log.Info($"SHOULDER_ENTITY entity={e} asset={name} cost={temp.m_Cost} linked={m_ShoulderLinks.Contains(e)} components={string.Join(",", names)}");
            }
            var layer = EntityManager.HasComponent<SurfaceLayerData>(e) ? EntityManager.GetComponentData<SurfaceLayerData>(e).m_Layer.ToString() : "missing";
            var owner = EntityManager.HasComponent<Owner>(e) ? EntityManager.GetComponentData<Owner>(e).m_Owner.ToString() : "none";
            int count = 0, worst = -1;
            float maximum = 0;
            if (EntityManager.HasBuffer<Node>(e))
            {
                var nodes = EntityManager.GetBuffer<Node>(e, true);
                count = nodes.Length;
                if (count > 0 && (long)count * m_Finish.Surface.Length <= 250000)
                    for (int i = 0; i < m_Finish.Surface.Length; i++)
                    {
                        float nearest = float.MaxValue;
                        foreach (var n in nodes) nearest = math.min(nearest, math.distancesq(n.m_Position.xz, m_Finish.Surface[i]));
                        if (nearest > maximum || worst < 0) { maximum = nearest; worst = i; }
                    }
            }
            Mod.log.Info($"SURFACE_CANDIDATE entity={e} original={temp.m_Original} flags={temp.m_Flags} surface={EntityManager.HasComponent<Surface>(e)} prefab={prefab} layer={layer} owner={owner} storage={EntityManager.HasComponent<Storage>(e)} nodes={count} worstPlannedNode={worst} maxOffsetM={(worst < 0 ? -1f : math.sqrt(maximum)):F4} toleranceM=0.0200");
        }

        private bool MatchesSurface(Entity surface)
        {
            if (!Alive(surface) || !EntityManager.HasComponent<Surface>(surface) ||
                !EntityManager.HasComponent<PrefabRef>(surface) ||
                EntityManager.GetComponentData<PrefabRef>(surface).m_Prefab != m_SurfacePrefab ||
                !EntityManager.HasComponent<SurfaceLayerData>(surface) ||
                EntityManager.GetComponentData<SurfaceLayerData>(surface).m_Layer != SurfaceLayer.Above ||
                EntityManager.HasComponent<Owner>(surface) || EntityManager.HasComponent<Storage>(surface) ||
                !EntityManager.HasBuffer<Node>(surface)) return false;
            var ring = EntityManager.GetBuffer<Node>(surface, true);
            if (ring.Length != m_Finish.Surface.Length) return false;
            foreach (float2 point in m_Finish.Surface)
            {
                bool found = false;
                foreach (var node in ring) found |= math.distancesq(node.m_Position.xz, point) < .0004f;
                if (!found) return false;
            }
            return true;
        }

        private LandfillOutwardGradeCell[] ReadCells() =>
            EntityManager.GetBuffer<LandfillOutwardGradeCell>(m_Site, true).AsNativeArray().ToArray();

        private bool Countdown(ref LandfillOutwardConstructionWork work)
        {
            uint frame = m_Simulation.frameIndex;
            uint advance = m_Simulation.selectedSpeed > 0 ? unchecked(frame - m_LastFrame) : 0;
            m_LastFrame = frame;
            if (advance > 0 && work.RemainingTicks > 0)
            {
                work.RemainingTicks -= Math.Min(advance, work.RemainingTicks);
                EntityManager.SetComponentData(m_Site, work);
            }
            return work.RemainingTicks == 0;
        }

        private float m_EditDeadline;

        private bool ReadyForTimedWrite()
        {
            var active = m_Tools.activeTool;
            // Require the normal selection tool even if a cover override is enabled.
            if (active is NetToolSystem) m_Surface.CoverToolReady(m_Site);
            else if (active is DefaultToolSystem &&
                     m_Surface.NoCompetingTimedDefinitions(Entity.Null, allowActiveSelections: true))
                return true;
            if (m_EditDeadline == 0f)
            {
                m_EditDeadline = UTime.realtimeSinceStartup + 15f;
                Mod.log.Info($"GRADE_EDIT_WAIT site={m_Site} stage={m_Step} tool={active?.GetType().Name} shoulder={m_SurfaceIndex}");
            }
            Require(UTime.realtimeSinceStartup < m_EditDeadline,
                "An edit is still active. Finish or cancel it, switch to the selection tool and retry Pre-capping.");
            return false;
        }

        private void SetCountdown(ref LandfillOutwardConstructionWork work, Step step, uint ticks)
        {
            m_EditDeadline = 0f;
            work.RemainingTicks = ticks;
            EntityManager.SetComponentData(m_Site, work);
            m_LastFrame = m_Simulation.frameIndex;
            m_Step = step;
        }

        private void PauseForWrite()
        {
            if (m_WritingGround) return;
            m_PreviousSimulationSpeed = m_Simulation.selectedSpeed;
            m_WritingGround = true;
            m_Simulation.selectedSpeed = 0f;
        }

        private void ResumeAfterWrite()
        {
            if (m_WritingGround && m_Simulation.selectedSpeed == 0f)
                m_Simulation.selectedSpeed = m_PreviousSimulationSpeed;
            m_WritingGround = false;
        }

        private void PrepareGradeBatches()
        {
            var cells = ReadCells();
            m_GradeBatch = 0;
            if (!EntityManager.HasBuffer<LandfillGradingOperation>(m_Site))
            {
                m_GradeBatches = new[] { (0, cells) };
                return;
            }
            var operations = EntityManager.GetBuffer<LandfillGradingOperation>(m_Site, true);
            Require(operations.Length == cells.Length, "The grading operations do not match the saved terrain. Approve the plan again.");
            var byLocation = new Dictionary<int, List<LandfillOutwardGradeCell>>();
            for (int i = 0; i < cells.Length; i++)
            {
                int location = operations[i].Location;
                if (!byLocation.TryGetValue(location, out var batch)) byLocation.Add(location, batch = new List<LandfillOutwardGradeCell>());
                batch.Add(cells[i]);
            }
            // Every cell is applied once. A corner follows its two adjoining edges.
            int edges = EntityManager.GetBuffer<LandfillPreparationOutline>(m_Site, true).Length;
            m_GradeBatches = byLocation.OrderBy(batch => GradeSequence(batch.Key, edges))
                .Select(batch => (batch.Key, batch.Value.ToArray())).ToArray();
        }

        private static int GradeSequence(int location, int edges) => location > 0 ? 2 * location :
            location == -1 ? 2 * edges + 1 : -2 * location + 1;

        private static string OperationLabel(int location) => location > 0 ? $"Edge {location}" :
            location < 0 ? $"Corner {-location}" : "the saved terrain";

         protected override void OnGameLoadingComplete(Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);
            if (purpose != Purpose.LoadGame || mode != GameMode.Game) return;
            using var sites = m_ClearedSites.ToEntityArray(Allocator.Temp);
            foreach (var site in sites) LandfillClearedPlant.Apply(EntityManager, site, false);
        }

        private Entity[] m_BulldozedPlants;
        private Entity[] ReadExteriorPlants()
        {
            var pieces = EntityManager.GetBuffer<LandfillCornerFinish>(m_Site, true).AsNativeArray().ToArray();
            var plants = new List<Entity>();
            using var candidates = m_Plants.ToEntityArray(Allocator.TempJob);
            using var positions = m_Plants.ToComponentDataArray<Game.Objects.Transform>(Allocator.TempJob);
            var outline = EntityManager.GetBuffer<LandfillPreparationOutline>(m_Site, true);
            var interior = new float2[outline.Length];
            for (int k=0;k<outline.Length;k++) interior[k]=outline[k].Position.xz;
            Require(interior.Length>=3, "Survey the landfill boundary again before clearing.");
            float2 minimum=interior[0], maximum=minimum;
            foreach(var point in interior) { minimum=math.min(minimum,point); maximum=math.max(maximum,point); }
            for (int k=0;k<positions.Length;k++)
            {
                float2 at=positions[k].m_Position.xz;
                if (math.all(at>=minimum) && math.all(at<=maximum) &&
                    LandfillOutwardCornerGrade.InsideRing(interior,at)) plants.Add(candidates[k]);
            }
            foreach (var piece in pieces)
            {
                var ring = piece.Surface;
                if (ring.Length < 3) continue;
                float2 lo = ring[0], hi = lo;
                foreach (var p in ring) { lo = math.min(lo, p); hi = math.max(hi, p); }
                for (int i = 0; i < positions.Length; i++)
                {
                    float2 p = positions[i].m_Position.xz;
                    if (math.any(p < lo) || math.any(p > hi)) continue;
                    bool inside = false;
                    var a = ring[ring.Length - 1];
                    foreach (var b in ring)
                    {
                        if ((a.y > p.y) != (b.y > p.y) && p.x < a.x + (p.y-a.y)*(b.x-a.x)/(b.y-a.y)) inside = !inside;
                        a = b;
                    }
                    if (inside) plants.Add(candidates[i]);
                }
            }
            return plants.Distinct().ToArray();
        }
        private void VerifyReviewedPlants()
        {
            Require(m_ReviewedPlants!=null && new HashSet<Entity>(m_ReviewedPlants).SetEquals(ReadExteriorPlants()),
                "Landscaping changed. Begin Pre-capping again to review the new list.");
        }
        private void ClearExteriorPlants()
        {
            VerifyReviewedPlants();
            m_BulldozedPlants = m_ReviewedPlants;
            foreach (var plant in m_BulldozedPlants) EntityManager.AddComponent<Deleted>(plant);
            Mod.log.Info($"EXTERIOR_PLANTS site={m_Site} bulldozed={m_BulldozedPlants.Length}");
        }

        // Only accept an already hidden lane when its selection copy proves
        // the game hid it for a hover over this particular area.
        private bool CanClipStock(Entity lane)
        {
            if (!Alive(lane) || EntityManager.HasComponent<Temp>(lane) || EntityManager.HasComponent<Overridden>(lane)) return false;
            if (!EntityManager.HasComponent<Hidden>(lane)) return true;
            if (!(m_Tools.activeTool is DefaultToolSystem) || !m_Preparation.TryRead(m_Site, out var project) ||
                !EntityManager.HasComponent<Curve>(lane) || !EntityManager.HasComponent<PrefabRef>(lane)) return false;
            using var previews = m_FenceSelections.ToEntityArray(Allocator.Temp);
            foreach (var preview in previews)
            {
                var owner = EntityManager.GetComponentData<Owner>(preview).m_Owner;
                if (!EntityManager.HasComponent<Temp>(owner)) continue;
                var parent = EntityManager.GetComponentData<Temp>(owner);
                if (parent.m_Original != project.Area || parent.m_Flags != TempFlags.Select ||
                    EntityManager.GetComponentData<Temp>(preview).m_Flags != TempFlags.Select ||
                    EntityManager.GetComponentData<PrefabRef>(preview).m_Prefab != EntityManager.GetComponentData<PrefabRef>(lane).m_Prefab) continue;
                if (LandfillCornerFenceHold.SameFootprint(EntityManager.GetComponentData<Curve>(preview).m_Bezier,
                    EntityManager.GetComponentData<Curve>(lane).m_Bezier)) return true;
            }
            return false;
        }

        private double m_FenceWaitUntil;
        private bool StockAvailable()
        {
            var lanes=ReadFenceRoutes().SelectMany(route=>new[]{route.Incoming,route.Outgoing}).Distinct().ToArray();
            Require(lanes.All(Alive),"A stock fence section changed. Survey the current boundary and retry.");
            if(lanes.All(CanClipStock))
            {
                m_FenceWaitUntil=0;
                return true;
            }
            double now=UTime.realtimeSinceStartupAsDouble;
            if(m_FenceWaitUntil==0) m_FenceWaitUntil=now+15;
            Require(now<m_FenceWaitUntil,"The stock fence is still hidden. Move the pointer off the landfill and retry.");
            return false;
        }

        private void HideStockFence()
        {
            var lanes = ReadFenceRoutes().SelectMany(route => new[] { route.Incoming, route.Outgoing }).Distinct().ToArray();
            foreach (Entity lane in lanes)
                Require(CanClipStock(lane),
                    "A stock fence section is already hidden or unavailable.");
            var twins = lanes.SelectMany(lane => m_Preparation.MatchingBorderTwins(lane))
                .Except(lanes).Where(CanClipStock).ToArray();
            foreach (var twin in twins) Mod.log.Info($"WORK_FENCE_TWIN site={m_Site} lane={twin}");
            lanes = lanes.Concat(twins).Distinct().ToArray();
            foreach (var lane in lanes)
                Require(!EntityManager.HasComponent<LandfillWorkClip>(lane) &&
                    (!EntityManager.HasBuffer<CutRange>(lane) || EntityManager.GetBuffer<CutRange>(lane,true).Length == 0),
                    "A native access opening changed. Resurvey the landfill.");
            EntityManager.AddBuffer<LandfillGradingWorkFence>(m_Site);
            foreach (Entity lane in lanes)
            {
                EntityManager.GetBuffer<LandfillGradingWorkFence>(m_Site).Add(new LandfillGradingWorkFence { Lane = lane });
                EntityManager.AddComponentData(lane, new LandfillWorkClip { HadBuffer = EntityManager.HasBuffer<CutRange>(lane) });
                ClipStock(lane);
            }
            Mod.log.Info($"WORK_FENCE_CLIPPED site={m_Site} lanes={lanes.Length}");
        }

        private void ClipStock(Entity lane)
        {
            var cuts = EntityManager.HasBuffer<CutRange>(lane) ? EntityManager.GetBuffer<CutRange>(lane)
                : EntityManager.AddBuffer<CutRange>(lane);
            bool empty=cuts.Length==0;
            if(empty) cuts.Add(new CutRange { m_CurveDelta = new Bounds1(0f, 1f) });
            // Fence meshes can still draw with a full cut. Hold visibility on
            // the recorded originals until the atomic swap or rollback.
            if(HoldWorkMesh(lane) || empty) EntityManager.AddComponent<BatchesUpdated>(lane);
        }

        private bool HoldWorkMesh(Entity lane)
        {
            if(!Alive(lane) || !EntityManager.HasComponent<LandfillWorkClip>(lane) ||
               EntityManager.HasComponent<Temp>(lane)) return false;
            bool changed=false;
            if(!EntityManager.HasComponent<Overridden>(lane)){
                EntityManager.AddComponent<Overridden>(lane);
                EntityManager.AddComponent<Updated>(lane);
                changed=true;
            }
            if(EntityManager.HasComponent<Hidden>(lane)) return changed;
            EntityManager.AddComponent<Hidden>(lane);
            return true;
        }

        private void ReleaseClips()
        {
            if (!EntityManager.HasBuffer<LandfillGradingWorkFence>(m_Site)) return;
            var records = EntityManager.GetBuffer<LandfillGradingWorkFence>(m_Site,true).AsNativeArray().ToArray();
            foreach (var record in records)
            {
                var lane = record.Lane;
                if (!Alive(lane) || !EntityManager.HasComponent<LandfillWorkClip>(lane)) continue;
                if (EntityManager.HasBuffer<CutRange>(lane))
                {
                    var cuts = EntityManager.GetBuffer<CutRange>(lane);
                    if (cuts.Length == 1 && cuts[0].m_CurveDelta.min == 0f && cuts[0].m_CurveDelta.max == 1f)
                    {
                        if (EntityManager.GetComponentData<LandfillWorkClip>(lane).HadBuffer) cuts.Clear();
                        else EntityManager.RemoveComponent<CutRange>(lane);
                    }
                }
                EntityManager.RemoveComponent<LandfillWorkClip>(lane);
                EntityManager.RemoveComponent<Overridden>(lane);
                EntityManager.AddComponent<Updated>(lane);
                if(EntityManager.HasComponent<Hidden>(lane)) EntityManager.RemoveComponent<Hidden>(lane);
                EntityManager.AddComponent<BatchesUpdated>(lane);
            }
        }

        private void HideWorkSelections()
        {
            var originals=EntityManager.GetBuffer<LandfillGradingWorkFence>(m_Site,true).AsNativeArray().ToArray();
            foreach(var record in originals)
                if(HoldWorkMesh(record.Lane)) EntityManager.AddComponent<BatchesUpdated>(record.Lane);
            if (m_FenceSelections.IsEmptyIgnoreFilter || !m_Preparation.TryRead(m_Site, out var project)) return;
            using var previews = m_FenceSelections.ToEntityArray(Allocator.Temp);
            foreach (var preview in previews)
            {
                var owner = EntityManager.GetComponentData<Owner>(preview).m_Owner;
                if (!EntityManager.HasComponent<Temp>(owner)) continue;
                var selection = EntityManager.GetComponentData<Temp>(owner);
                if (selection.m_Original != project.Area || selection.m_Flags != TempFlags.Select ||
                    EntityManager.GetComponentData<Temp>(preview).m_Flags != TempFlags.Select) continue;
                bool match = false;
                foreach (var fence in EntityManager.GetBuffer<LandfillGradingWorkFence>(m_Site, true))
                {
                    if (!Alive(fence.Lane) || !EntityManager.HasComponent<Curve>(fence.Lane) ||
                        !EntityManager.HasComponent<PrefabRef>(fence.Lane) ||
                        EntityManager.GetComponentData<PrefabRef>(preview).m_Prefab != EntityManager.GetComponentData<PrefabRef>(fence.Lane).m_Prefab) continue;
                    if (LandfillCornerFenceHold.SameFootprint(EntityManager.GetComponentData<Curve>(preview).m_Bezier,
                        EntityManager.GetComponentData<Curve>(fence.Lane).m_Bezier)) { match = true; break; }
                }
                if (!match) continue;
                // Selection rendering strips Hidden every frame. Retire only this transient
                // Select copy, matching the permanent replacement route's hover handling.
                EntityManager.AddComponent<Deleted>(preview);
            }
        }

        private void RestoreStockVisibility()
        {
            ReleaseClips();
            if (!EntityManager.HasBuffer<LandfillGradingWorkFence>(m_Site)) return;
            var fences = EntityManager.GetBuffer<LandfillGradingWorkFence>(m_Site, true).AsNativeArray().ToArray();
            foreach (var fence in fences)
            {
                if (!Alive(fence.Lane) || !EntityManager.HasComponent<Hidden>(fence.Lane)) continue;
                EntityManager.RemoveComponent<Hidden>(fence.Lane);
                EntityManager.AddComponent<BatchesUpdated>(fence.Lane);
            }
            EntityManager.RemoveComponent<LandfillGradingWorkFence>(m_Site);
        }

        private List<LandfillOutwardFenceRoute> ReadFenceRoutes()
        {
            Require(m_Preparation.TryRead(m_Site, out var project), "The recorded landfill is unavailable.");
            var points = EntityManager.GetBuffer<LandfillPreparationOutline>(m_Site, true);
            var outline = new float2[points.Length];
            for (int i = 0; i < outline.Length; i++) outline[i] = points[i].Position.xz;
            var finishes = EntityManager.GetBuffer<LandfillCornerFinish>(m_Site, true).AsNativeArray().ToArray();
            return finishes.Length > 1 ? LandfillOutwardFenceRoute.ReadSubsections(EntityManager, project.Area, outline, finishes) :
                new List<LandfillOutwardFenceRoute> { LandfillOutwardFenceRoute.Read(EntityManager, project.Area, outline, finishes[0],
                    singleShoulder: m_Preparation.MixedShoulderEdge(m_Site) >= 0) };
        }

        // Compare the settled terrain with pre-work samples at identical world coordinates.
        private void LogUniformSurface()
        {
            if(!EntityManager.HasComponent<LandfillPreparationDraft>(m_Site))return;
            var choices=EntityManager.GetComponentData<LandfillPreparationDraft>(m_Site).Choices;
            var grid=m_Terrain.GetHeightData(waitForPending:true);
            float Live(int2 pixel){
                float2 p=(float2)pixel/grid.scale.xz-grid.offset.xz;
                return TerrainUtils.SampleHeight(ref grid,new float3(p.x,0,p.y));
            }
            foreach(var batch in m_GradeBatches){
                int offset=(batch.Location-1)*3;
                if(offset<0||offset+1>=choices.Length||choices[offset]!=3||
                    !LandfillPreparationSystem.UsesUniform(choices[offset+1]))continue;
                var layer=batch.Cells.Where(c=>c.Units>0).ToArray();
                if(layer.Length==0)continue;
                float unit=1f/grid.scale.y;
                int top=layer.Max(c=>(int)math.round(c.Height*grid.scale.y)+c.Units);
                var live=layer.ToDictionary(c=>c.Pixel,c=>Live(c.Pixel));
                var pad=layer.Where(c=>(int)math.round(c.Height*grid.scale.y)+c.Units>=top-1).Select(c=>live[c.Pixel]).ToArray();
                float peak=0,edge=0,fall=0,error=0;
                int over=0,links=0;
                foreach(var c in layer){
                    float y=live[c.Pixel];
                    error=math.max(error,math.abs(y-c.Height-c.Units*unit));
                    for(int j=-1;j<=1;j++)for(int i=-1;i<=1;i++){
                        if(i==0&&j==0)continue;
                        int2 q=c.Pixel+new int2(i,j);
                        float d=math.length(new float2(i,j)/grid.scale.xz);
                        if(live.TryGetValue(q,out var h)){
                            if(y<=h)continue;
                            float slope=(y-h)/d;
                            peak=math.max(peak,slope);
                            if(slope>.2501f)over++;
                            links++;
                        }else{
                            float s=(y-Live(q))/d;
                            edge=math.max(edge,s);
                            fall=math.max(fall,-s);
                        }
                    }
                }
                Mod.log.Info($"UNIFORM_LIVE location={batch.Location} cells={layer.Length} units={layer.Sum(c=>(long)c.Units)} topCells={pad.Length} min={pad.Min():F4} max={pad.Max():F4} mean={pad.Average():F4} maxRise={layer.Max(c=>live[c.Pixel]-c.Height):F4} maxError={error:F4} maxSlopePct={peak*100:F3} over25={over}/{links} outsideDownPct={edge*100:F3} outsideUpPct={fall*100:F3} unit={unit:F5}");
            }
        }

        private void LogReceivingHeights()
        {
            if (!EntityManager.HasBuffer<LandfillGradingMound>(m_Site)) return;
            var terrain = m_Terrain.GetHeightData(waitForPending:true);
            var cells = ReadCells();
            foreach (var mound in EntityManager.GetBuffer<LandfillGradingMound>(m_Site,true))
            {
                int count=0;
                float rise=float.NegativeInfinity, before=0, after=0, expected=0;
                float2 peak=default;
                foreach (var cell in cells)
                {
                    float2 p=(float2)cell.Pixel/terrain.scale.xz-terrain.offset.xz;
                    if (math.distance(p,mound.Center)>=mound.Radius || cell.Units<=0) continue;
                    count++;
                    float live=TerrainUtils.SampleHeight(ref terrain,new float3(p.x,0,p.y));
                    if (live-cell.Height<=rise) continue;
                    peak=p; rise=live-cell.Height; before=cell.Height; after=live; expected=cell.Units/terrain.scale.y;
                }

                // Read the composed surface before Capping. Bound the survey per mound.
                if (count > 0)
                {
                    float2 center = mound.Center;
                    float Sample(float2 p) => TerrainUtils.SampleHeight(ref terrain, new float3(p.x,0,p.y));
                    float top = Sample(center);
                    float minPad = top, maxPad = top;
                    int flat = 0, tested = 0;
                    for (int z=-24; z<=24; z++)
                    for (int x=-24; x<=24; x++)
                    {
                        if (x*x+z*z>576) continue;
                        float h = Sample(center + new float2(x,z)*.25f);
                        minPad=math.min(minPad,h); maxPad=math.max(maxPad,h);
                        tested++;
                        if (math.abs(h-top)<=.05f) flat++;
                    }
                    var survey = new System.Text.StringBuilder();
                    for(int i=0;i<24;i++)
                    {
                        float a=i*math.PI/12f;
                        var dir=new float2(math.cos(a),math.sin(a));
                        if(i!=0) survey.Append('|');
                        for(int j=0;j<=math.min(80,(int)(mound.Radius*2));j++)
                        {
                            if(j!=0) survey.Append(',');
                            survey.Append(Sample(center+dir*(j*.5f)).ToString("F3",System.Globalization.CultureInfo.InvariantCulture));
                        }
                    }
                    Mod.log.Info($"MOUND_SURVEY edge={mound.Edge+1} centerHeight={top:F3} min6={minPad:F3} max6={maxPad:F3} within5cm={flat}/{tested} stepM=0.5 stepDeg=15 rays={survey}");
                }
                Mod.log.Info($"MOUND_ACTUAL edge={mound.Edge+1} center={mound.Center} radius={mound.Radius:F2} cells={count} peakRiseAt={peak} original={before:F3} live={after:F3} rise={rise:F3} target={expected:F3}");
            }
        }

        private bool TerrainMatches(LandfillOutwardGradeCell[] cells, ushort[] raw, bool restoring)
        {
            var terrain = restoring ? default : m_Terrain.GetHeightData(waitForPending: true);
            var (first, size) = LandfillOutwardTerrainPatch.BoundsOf(cells);
            foreach (var cell in cells)
            {
                int delta = restoring ? 0 : cell.Units;
                int2 local = cell.Pixel - first;
                int rawHeight = raw[local.y * size.x + local.x];
                if (rawHeight != cell.RawBefore + delta)
                {
                    m_LastPatchMismatch = $"Heightmap cell {cell.Pixel} returned {rawHeight}, expected {cell.RawBefore + delta}.";
                    return false;
                }
                if (restoring) continue;
                float2 point = (float2)cell.Pixel / terrain.scale.xz - terrain.offset.xz;
                float actual = TerrainUtils.SampleHeight(ref terrain, new float3(point.x, 0, point.y));
                float difference = actual - cell.Height - delta / terrain.scale.y;
                if (math.abs(difference) > .5f)
                {
                    m_LastPatchMismatch = $"Ground at ({point.x:F1}, {point.y:F1}) is {math.abs(difference):F5} m {(difference > 0 ? "above" : "below")} plan. Allowed difference is 0.50 m.";
                    return false;
                }
            }
            return true;
        }

        // Read the neighbours between patches too. A correct write on either
        // bank can still leave a row of untouched low ground between them.
        private void CheckMixedBank()
        {
            var faces=EntityManager.GetBuffer<LandfillCornerFinish>(m_Site,true).AsNativeArray().ToArray();
            if(!faces.Any(f=>f.Dirt)||!faces.Any(f=>!f.Dirt)) return;
            var outline=EntityManager.GetBuffer<LandfillPreparationOutline>(m_Site,true);
            var ring=new float2[outline.Length];
            for(int i=0;i<ring.Length;i++) ring[i]=outline[i].Position.xz;
            var dirt=new HashSet<int>(faces.Where(f=>f.Dirt).Select(f=>f.Node+1));
            var soil=new HashSet<int2>();
            var waste=new HashSet<int2>();
            var cuts=new Dictionary<int2,int>();
            foreach(var batch in m_GradeBatches){
                int op=batch.Location;
                bool bank=op>0?dirt.Contains(op):op<0&&(dirt.Contains(-op)||dirt.Contains(op==-1?ring.Length:-op-1));
                foreach(var c in batch.Cells){
                    (bank?soil:waste).Add(c.Pixel);
                    if(c.Units<0 && faces.Any(f=>!f.Dirt && f.Node+1==op)) cuts[c.Pixel]=op;
                }
            }
            var grid=m_Terrain.GetHeightData(waitForPending:true);
            float2 Point(int2 k)=>(float2)k/grid.scale.xz-grid.offset.xz;
            float Height(int2 k){
                var p=Point(k);
                return TerrainUtils.SampleHeight(ref grid,new float3(p.x,0,p.y));
            }
            string interior=LandfillPreparationSystem.CheckHybridInterior(cuts,Height,"live");
            Require(interior.Length==0,interior);
            string issue=LandfillPreparationSystem.MixedBankIssue(soil,waste,ring,grid.resolution.xz,Point,Height,$"live site={m_Site}");
            Require(issue.Length==0,issue);
        }

        private void Complete()
        {
            CheckMixedBank();
            var surfaces = EntityManager.GetBuffer<LandfillGradingWorkSurface>(m_Site, true).AsNativeArray().ToArray();
            for (m_SurfaceIndex = 0; m_SurfaceIndex < surfaces.Length; m_SurfaceIndex++)
            {
                SelectFinish();
                Entity exterior = surfaces[m_SurfaceIndex].Surface;
                Require(MatchesSurface(exterior) && EntityManager.HasBuffer<Triangle>(exterior) &&
                    EntityManager.GetBuffer<Triangle>(exterior, true).Length > 0, "An outward surface is missing its triangulation.");
            }
            // Revalidate and retire the original lanes in this same update.
            ReleaseClips();
            var routes = ReadFenceRoutes();
            bool singleShoulder = m_Preparation.MixedShoulderEdge(m_Site) >= 0 || m_Preparation.HasIndependentShoulders(m_Site);
            m_Preparation.TryRead(m_Site, out var project);
            var holds = new List<LandfillCornerFenceHold>();
            var replacements = new List<Entity>();
            var retiredHere = new List<Entity>();
            var terrain = m_Terrain.GetHeightData(waitForPending: true);
            var changed = new HashSet<int2>();
            foreach (var cell in ReadCells()) changed.Add(cell.Pixel);
            try
            {
                foreach (var route in routes)
                {
                var held = new LandfillCornerFenceHold { Incoming = route.IncomingCurve, Outgoing = route.OutgoingCurve };
                Entity fencePrefab = EntityManager.GetComponentData<PrefabRef>(route.Incoming).m_Prefab;
                var archetype = EntityManager.GetComponentData<NetLaneArchetypeData>(fencePrefab).m_AreaLaneArchetype;
                var curves = new Bezier4x3[route.Spans.Count];
                float halfBase = MeasureFenceBase(fencePrefab);
                float baseAir=0, baseBurial=0;
                FitGroundSpans(route);
                float below = 0, above = 0;
                for (int span = 0; span < route.Spans.Count; span++)
                {
                    var curve = route.Spans[span];
                    // Retained flanks can cross raised banks. Preserve the two
                    // original tie-ins where surrounding ground was untouched.
                    curves[span] = new Bezier4x3(Height(curve.a, span!=0 || route.FirstShoulderSpan==0), Height(curve.b,true),
                        Height(curve.c,true), Height(curve.d,span!=curves.Length-1 || route.LastFlankStart==curves.Length));
                }
                for (int span = 1; span < curves.Length; span++)
                {
                    // Use the measured shoulder endpoint on both sides of each tie-in.
                    var before = curves[span - 1];
                    var after = curves[span];
                    float3 join = span == route.FirstShoulderSpan ? after.a : before.d;
                    curves[span - 1] = new Bezier4x3(before.a, before.b, before.c + join - before.d, join);
                    curves[span] = new Bezier4x3(join, after.b + join - after.a, after.c, after.d);
                }
                for (int span = 0; span < curves.Length; span++)
                {
                    Entity original = span == route.Spans.Count - 1 ? route.Outgoing : route.Incoming;
                    {
                        // Interpolate the actual span at thirds, after tying its ends.
                        var c = curves[span];
                        float p = 27f * Height(MathUtils.Position(c, 1f/3f), true).y - 8f*c.a.y - c.d.y;
                        float q = 27f * Height(MathUtils.Position(c, 2f/3f), true).y - c.a.y - 8f*c.d.y;
                        var b = c.b;
                        var d = c.c;
                        b.y = (2f*p-q)/18f;
                        d.y = (2f*q-p)/18f;
                        curves[span] = new Bezier4x3(c.a,b,d,c.d);
                        // A cubic through thirds can dip under the terrain between
                        // samples. Lift only the interior handles, keeping joins fixed.
                        float lift = 0f;
                        for (int tick = 1; tick < 12; tick++)
                        {
                            float t = tick / 12f;
                            var pos = MathUtils.Position(curves[span], t);
                            lift = math.max(lift, (Height(pos,true).y - pos.y - .06f) / (3f*t*(1f-t)));
                        }
                        if (lift > 0f)
                        {
                            b.y += math.min(lift,.45f);
                            d.y += math.min(lift,.45f);
                            curves[span] = new Bezier4x3(c.a,b,d,c.d);
                        }
                        // A straight ramp can track a terrain cell better than
                        // a cubic with lifted handles on a sharp change of grade.
                        var ramp = new Bezier4x3(c.a,new float3(c.b.x,math.lerp(c.a.y,c.d.y,1f/3f),c.b.z),
                            new float3(c.c.x,math.lerp(c.a.y,c.d.y,2f/3f),c.c.z),c.d);
                        if (PeakGap(ramp) < PeakGap(curves[span])) curves[span] = ramp;
                        // Adjust each handle independently at a crest or hollow. Keep
                        // the surveyed horizontal route and both end posts fixed.
                        float bestGap = PeakGap(curves[span]);
                        if (bestGap > .018f)
                        {
                            for (float step = .5f; step >= .015625f; step *= .5f)
                            {
                                var basis = curves[span];
                                for (int u = -1; u <= 1; u++)
                                for (int v = -1; v <= 1; v++)
                                {
                                    if (u == 0 && v == 0) continue;
                                    var trial = new Bezier4x3(basis.a, basis.b + new float3(0,u*step,0),
                                        basis.c + new float3(0,v*step,0), basis.d);
                                    float gapScore = PeakGap(trial);
                                    if (gapScore >= bestGap) continue;
                                    curves[span] = trial;
                                    bestGap = gapScore;
                                }
                            }
                        }
                        for (int tick = 1; tick < 24; tick++)
                        {
                            var pos = MathUtils.Position(curves[span], tick / 24f);
                            float gap = pos.y - Height(pos,true).y;
                            below = math.max(below,-gap);
                            above = math.max(above,gap);
                        }
                    }
                    // Keep plan endpoints coincident even on bends. Weld after fitting.
                    curves[span]=FitContact(curves[span],halfBase,
                        span>route.FirstShoulderSpan && span<route.LastFlankStart,
                        span>=route.FirstShoulderSpan && span+1<route.LastFlankStart);
                    // Seat the rail on the high side of its measured base on cross slopes.
                    // Keep the two native access anchors fixed and cap the extra lift.
                    var rail=curves[span];
                    float rise=0f;
                    for(int j=0;j<=24;j++)
                    {
                        var pt=MathUtils.Position(rail,j/24f);
                        rise=math.max(rise,BaseGround(pt,rail.d.xz-rail.a.xz,halfBase).y-pt.y);
                    }
                    if(rise>.025f)
                    {
                        float lift=math.min(.065f,rise-.025f);
                        if(span>0 || route.FirstShoulderSpan==0) rail.a.y+=lift;
                        if(span+1<curves.Length || route.LastFlankStart==curves.Length) rail.d.y+=lift;
                        rail.b.y+=lift; rail.c.y+=lift;
                        curves[span]=rail;
                    }
                }
                float maxStep=0;
                for(int i=1;i<curves.Length;i++)
                {
                    var left=curves[i-1];
                    var right=curves[i];
                    if(math.distancesq(left.d.xz,right.a.xz)>.0001f) continue;
                    maxStep=math.max(maxStep,math.abs(left.d.y-right.a.y));
                    var post=(left.d+right.a)*.5f;
                    left.c+=post-left.d;
                    right.b+=post-right.a;
                    left.d=right.a=post;
                    curves[i-1]=left;
                    curves[i]=right;
                }
                Mod.log.Info($"FENCE_SHARED_POST spans={curves.Length} maxStepBefore={maxStep:F4}");
                for(int span=0;span<curves.Length;span++)
                {
                    Entity original = span == route.Spans.Count - 1 ? route.Outgoing : route.Incoming;
                    var rail=curves[span];
                    for(int j=0;j<=48;j++)
                    {
                        var p=MathUtils.Position(rail,j/48f);
                        var band=BaseGround(p,rail.d.xz-rail.a.xz,halfBase);
                        baseAir=math.max(baseAir,p.y-band.x);
                        baseBurial=math.max(baseBurial,band.y-p.y);
                    }
                    // Cloning a live lane also clones its engine-owned culling index and
                    // mesh instance handles. The native prefab archetype starts them empty.
                    Entity replacement = EntityManager.CreateEntity(archetype);
                    replacements.Add(replacement);
                    held.Replacements.Add(replacement);
                    EntityManager.SetComponentData(replacement, new PrefabRef(fencePrefab));
                    EntityManager.AddComponentData(replacement, new Owner(project.Area));
                    EntityManager.SetComponentData(replacement, EntityManager.GetComponentData<AreaLane>(original));
                    // Access openings are already excluded by the route. A traffic
                    // cut on every short span would open a hole in each panel.
                    var railUtility=EntityManager.GetComponentData<Game.Net.UtilityLane>(original);
                    railUtility.m_Flags &= ~Game.Net.UtilityLaneFlags.CutForTraffic;
                    EntityManager.SetComponentData(replacement, railUtility);
                    int start = route.FirstPathNode + span * 3;
                    EntityManager.SetComponentData(replacement, new Lane
                    {
                        m_StartNode = new PathNode(project.Area, (ushort)start),
                        m_MiddleNode = new PathNode(project.Area, (ushort)(start + 1)),
                        m_EndNode = new PathNode(project.Area, (ushort)(start + 2))
                    });
                    EntityManager.SetComponentData(replacement,
                        new Curve { m_Bezier = curves[span], m_Length = MathUtils.Length(curves[span]) });
                    if (!EntityManager.HasComponent<Created>(replacement)) EntityManager.AddComponent<Created>(replacement);
                    if (!EntityManager.HasComponent<Updated>(replacement)) EntityManager.AddComponent<Updated>(replacement);
                    if (!EntityManager.HasComponent<BatchesUpdated>(replacement)) EntityManager.AddComponent<BatchesUpdated>(replacement);
                }
                Mod.log.Info($"FENCE_GROUND lane={route.Incoming} spans={curves.Length} below={below:F3} above={above:F3}");
                Mod.log.Info($"FENCE_BASE_FIT half={halfBase:F4} air={baseAir:F4} buried={baseBurial:F4}");
                holds.Add(held);
                }
                for (m_SurfaceIndex = 0; m_SurfaceIndex < surfaces.Length; m_SurfaceIndex++)
                {
                    SelectFinish();
                    m_Surface.RegisterExteriorCover(surfaces[m_SurfaceIndex].Surface, m_Site, m_Finish.Node,
                        corner: !singleShoulder, dirt: m_Finish.Dirt);
                }
                var heldFences = EntityManager.AddBuffer<LandfillCornerFenceHold>(project.Area);
                foreach (var held in holds) heldFences.Add(held);
                // Only retire survey-confirmed twins after the replacement fence exists.
                // Abort before commit restores both copies via the work buffer.
                var opened = EntityManager.GetBuffer<LandfillGradingWorkFence>(m_Site,true).AsNativeArray().ToArray();
                var stockLanes = routes.SelectMany(route => new[] {route.Incoming,route.Outgoing}).Distinct().ToArray();
                var verifiedTwins = stockLanes.SelectMany(lane => m_Preparation.MatchingBorderTwins(lane))
                    .Except(stockLanes).Intersect(opened.Select(record => record.Lane)).ToArray();
                foreach (var twin in verifiedTwins) RetireStock(twin);
                foreach (var route in routes)
                {
                    RetireStock(route.Incoming);
                    if (route.Outgoing != route.Incoming) RetireStock(route.Outgoing);
                }
                Mod.log.Info($"PLAYER_OUTWARD_COMMITTED site={m_Site} cells={changed.Count} " +
                    $"fenceSpans={replacements.Count} exteriorSurfaces={surfaces.Length} reducedCorner={m_Finish.Shortened}");
            }
            catch
            {
                foreach (Entity lane in replacements) Delete(lane);
                if (EntityManager.HasBuffer<LandfillCornerFenceHold>(project.Area))
                    EntityManager.RemoveComponent<LandfillCornerFenceHold>(project.Area);
                foreach (var lane in retiredHere)
                    if (EntityManager.Exists(lane) && EntityManager.HasComponent<Deleted>(lane))
                        EntityManager.RemoveComponent<Deleted>(lane);
                foreach (var route in routes)
                {
                    if (EntityManager.Exists(route.Incoming)) EntityManager.RemoveComponent<Deleted>(route.Incoming);
                    if (route.Outgoing != route.Incoming && EntityManager.Exists(route.Outgoing))
                        EntityManager.RemoveComponent<Deleted>(route.Outgoing);
                }
                throw;
            }
            FinishAndCap(project, singleShoulder ? "Mixed" : "Outward");

            void RetireStock(Entity lane)
            {
                retiredHere.Add(lane);
                EntityManager.AddComponent<BatchesUpdated>(lane);
                EntityManager.AddComponent<Deleted>(lane);
            }

            Bezier4x3 StraightSpan(float3 a, float3 b) =>
                new Bezier4x3(a, math.lerp(a,b,1f/3f), math.lerp(a,b,2f/3f), b);

            // Fit the final overlapped rail, including retained flanks. The
            // approved horizontal route and shared anchor posts stay fixed.
            float MeasureFenceBase(Entity prefab)
            {
                float width=0, bound=0;
                try
                {
                    var lane=World.GetExistingSystemManaged<PrefabSystem>().GetPrefab<NetLaneGeometryPrefab>(prefab);
                    foreach(var info in lane.m_Meshes)
                    {
                        if(info.m_RequireEditor || info.m_Mesh==null) continue;
                        var render=info.m_Mesh;
                        var size=MathUtils.Size(render.bounds);
                        bound=math.max(bound,math.min(size.x,size.z)*.5f);
                        var meshes=render.ObtainMeshes();
                        if(meshes==null) continue;
                        try
                        {
                            foreach(var mesh in meshes)
                            {
                                if(!mesh) continue;
                                Mod.log.Info($"FENCE_NATIVE mesh={render.name} size={size} bounds={mesh.bounds} readable={mesh.isReadable}");
                                if(!mesh.isReadable || mesh.vertexCount>100000) continue;
                                var vertices=mesh.vertices;
                                if(vertices.Length==0) continue;
                                float low=vertices.Min(v=>v.y);
                                var bottom=vertices.Where(v=>v.y<=low+.01f).ToArray();
                                float radius=bottom.Max(v=>math.abs(size.x<size.z?v.x:v.z));
                                Mod.log.Info($"FENCE_BASE vertices={bottom.Length} bottom={low:F4} radius={radius:F4}");
                                if(radius>.001f && radius<=.5f) width=math.max(width,radius);
                            }
                        }
                        finally { render.ReleaseMeshes(); }
                    }
                }
                catch(Exception e) { Mod.log.Info($"FENCE_BASE unavailable {e.Message}"); }
                Mod.log.Info($"FENCE_BASE_SOURCE vertices={width:F4} bounds={bound:F4}");
                return width>0?width:bound>.001f && bound<=.5f?bound:.05f;
            }

            float2 BaseGround(float3 p,float2 direction,float radius)
            {
                var dx=math.normalizesafe(new float3(-direction.y,0,direction.x))*radius;
                float a=TerrainUtils.SampleHeight(ref terrain,p+dx),b=TerrainUtils.SampleHeight(ref terrain,p-dx);
                float c=TerrainUtils.SampleHeight(ref terrain,p);
                return new float2(math.min(c,math.min(a,b)),math.max(c,math.max(a,b)));
            }

            Bezier4x3 FitContact(Bezier4x3 curve,float radius,bool lapStart,bool lapEnd)
            {
                // Only independently overlapped ends may move. Preserve opening and stock joins.
                float2 direction=curve.d.xz-curve.a.xz;
                if(lapStart) curve.a.y=math.csum(BaseGround(curve.a,direction,radius))*.5f;
                if(lapEnd) curve.d.y=math.csum(BaseGround(curve.d,direction,radius))*.5f;
                var samples=new float4[47];
                float previous=0;
                for(int j=1;j<48;j++)
                {
                    float t=j/48f,s=1-t;
                    var p=MathUtils.Position(curve,t);
                    var band=BaseGround(p,direction,radius);
                    float target=math.csum(band)*.5f;
                    samples[j-1]=new float4(3*s*s*t,3*s*t*t,p.y-target,(band.y-band.x)*.5f);
                    previous=math.max(previous,math.abs(p.y-target)+(band.y-band.x)*.5f);
                }
                float Score(float2 shift)
                {
                    float worst=0,sum=0;
                    foreach(var sample in samples)
                    {
                        float error=math.abs(sample.z+math.dot(sample.xy,shift))+sample.w;
                        worst=math.max(worst,error);
                        sum+=error;
                    }
                    return worst+sum*.007f;
                }
                float2 best=float2.zero;
                float score=Score(best);
                for(float step=.25f;step>=.00195f && score>.003f;step*=.5f)
                {
                    var origin=best;
                    for(int u=-1;u<=1;u++)
                    for(int v=-1;v<=1;v++)
                    {
                        var candidate=origin+new float2(u,v)*step;
                        float cost=Score(candidate);
                        if(cost<score){score=cost;best=candidate;}
                    }
                }
                // A sharp grid crossing can fall inside the overlap. Minimize
                // both face errors together, allowing a small shared lap adjustment.
                var fit=new Bezier4x3(curve.a,curve.b+new float3(0,best.x,0),curve.c+new float3(0,best.y,0),curve.d);
                if(previous<.012f || !(lapStart || lapEnd)) return fit;
                float4 delta=0, winner=0;
                float peak=float.MaxValue;
                for(int iteration=0;iteration<72;iteration++)
                {
                    float worst=-1;
                    float4 gradient=0;
                    for(int j=0;j<=48;j++)
                    {
                        float t=j/48f,s=1-t;
                        var basis=new float4(lapStart?s*s*s:0,3*s*s*t,3*s*t*t,lapEnd?t*t*t:0);
                        float residual=math.dot(basis,delta), half=0;
                        if(j>0 && j<48)
                        {
                            var sample=samples[j-1];
                            residual+=sample.z+math.dot(sample.xy,best);
                            half=sample.w;
                        }
                        else
                        {
                            var post=j==0?curve.a:curve.d;
                            var band=BaseGround(post,direction,radius);
                            residual+=post.y-math.csum(band)*.5f;
                            half=(band.y-band.x)*.5f;
                        }
                        float error=math.abs(residual)+half;
                        if(error>worst){worst=error;gradient=basis*math.sign(residual);}
                    }
                    if(worst<peak){peak=worst;winner=delta;}
                    if(peak<.004f) break;
                    var limit=new float4(.018f,.12f,.12f,.018f);
                    delta=math.clamp(delta-gradient*(.045f/(1+iteration*.42f)),-limit,limit);
                }
                fit.a.y+=winner.x;fit.b.y+=winner.y;fit.c.y+=winner.z;fit.d.y+=winner.w;
                return fit;
            }

            float PeakGap(Bezier4x3 curve)
            {
                float peak = 0;
                for (int i = 1; i < 24; i++)
                {
                    var p = MathUtils.Position(curve,i/24f);
                    peak = math.max(peak, math.abs(p.y-Height(p,true).y));
                }
                return peak;
            }

            void FitGroundSpans(LandfillOutwardFenceRoute path)
            {
                // Reallocate only collinear subdivisions. Preserve all turns,
                // flanks, node reservations, opening endpoints and span count.
                int first = path.FirstShoulderSpan, stop = path.LastFlankStart;
                if (stop-first < 2) return;
                var pts = new List<float3> { Height(path.Spans[first].a,true) };
                for (int i = first; i < stop; i++)
                {
                    var end = Height(path.Spans[i].d,true);
                    int n = pts.Count;
                    if (n >= 2)
                    {
                        var u = pts[n-1].xz-pts[n-2].xz;
                        var v = end.xz-pts[n-1].xz;
                        if (math.dot(u,v)>0 && math.abs(u.x*v.y-u.y*v.x) < .003f*math.length(u+v))
                            pts.RemoveAt(n-1);
                    }
                    pts.Add(end);
                }
                int freed = stop-first+1-pts.Count;
                while (pts.Count <= stop-first)
                {
                    int split = -1;
                    float best = -1;
                    float3 joint = default;
                    for (int i = 1; i < pts.Count; i++)
                    {
                        var a = pts[i-1];
                        var b = pts[i];
                        float length = math.distance(a.xz,b.xz);
                        if (length < 2f) continue;
                        float score = length*.006f;
                        float3 at = Height(math.lerp(a,b,.5f),true);
                        // Grid-line crossings locate the actual change of
                        // slope more closely than uniform quarter-metre tests.
                        var ga=(a.xz+terrain.offset.xz)*terrain.scale.xz;
                        var gb=(b.xz+terrain.offset.xz)*terrain.scale.xz;
                        for(int axis=0;axis<2;axis++)
                        {
                            int line=(int)math.floor(math.min(ga[axis],gb[axis]))+1;
                            for(;line<math.max(ga[axis],gb[axis]);line++)
                                Consider((line-ga[axis])/(gb[axis]-ga[axis]));
                        }
                        int steps = math.clamp((int)math.ceil(length*4f), 8, 256);
                        for(int j=1;j<steps;j++) Consider((float)j/steps);
                        void Consider(float t)
                        {
                            if(math.min(t,1-t)*length < 1f) return;
                            var p=math.lerp(a,b,t);
                            var ground=Height(p,true);
                            float error=math.abs(p.y-ground.y);
                            if(error<=score) return;
                            score=error;
                            at=ground;
                        }
                        if (score <= best) continue;
                        best = score;
                        split = i;
                        joint = at;
                    }
                    if (split < 0) return;
                    pts.Insert(split,joint);
                }
                for (int i = first; i < stop; i++)
                    path.Spans[i] = StraightSpan(pts[i-first],pts[i-first+1]);
                Mod.log.Info($"FENCE_GROUND_FIT lane={path.Incoming} redistributed={freed}");
            }

            float3 Height(float3 point, bool newSpan = false)
            {
                if (newSpan)
                {
                    point.y = TerrainUtils.SampleHeight(ref terrain, point);
                    return point;
                }
                int2 pixel = (int2)math.round((point.xz + terrain.offset.xz) * terrain.scale.xz);
                for (int z = -1; z <= 1; z++)
                    for (int x = -1; x <= 1; x++)
                        if (changed.Contains(pixel + new int2(x, z)))
                        {
                            point.y = TerrainUtils.SampleHeight(ref terrain, point);
                            return point;
                        }
                return point;
            }
        }

        private void FinishAndCap(LandfillPreparationProject project, string direction)
        {
            Entity site = m_Site;
            m_Preparation.RecordAppliedGrade(site, ReadCells());
            m_Preparation.CommitParkRecord(site);
            if(EntityManager.HasBuffer<LandfillCornerFenceHold>(project.Area))
            {
                m_CheckPixels=ReadCells().Where(c=>c.Units>0).Select(c=>c.Pixel).ToArray();
                m_CheckArea=project.Area;
                m_CheckAt=UTime.realtimeSinceStartupAsDouble+5;
            }
            if (EntityManager.HasBuffer<LandfillGradingWorkFence>(site)) EntityManager.RemoveComponent<LandfillGradingWorkFence>(site);
            project.Phase = PreparationPhase.Ready;
            project.Design = PreparationDesign.KeepGrade;
            project.QuotedRevision = 0;
            EntityManager.SetComponentData(site, project);
            if (EntityManager.HasBuffer<LandfillGradingWorkSurface>(site))
                EntityManager.RemoveComponent<LandfillGradingWorkSurface>(site);
            EntityManager.RemoveComponent<LandfillTerrainPatchJournal>(site);
            EntityManager.RemoveComponent<LandfillOutwardConstructionWork>(site);
            Clear();
            m_Surface.StartCapping(site, staged: true);
            bool capping = m_Surface.HasCappingPlan(site);
            Report(site, capping ? "" :
                $"{direction} grading finished. " + m_Surface.CappingStatus(site) + " Select Continue to Capping after resolving the issue.", failed: !capping);
        }

        private string Cancel(string reason, bool failed = false, bool terrainRestored = false)
        {
            Entity site = m_Site;
            if (m_Step == Step.VerifyRollback && !terrainRestored) return "Verifying the restored grade.";
            RetireTool();
            if (EntityManager.HasComponent<LandfillOutwardConstructionWork>(site))
            {
                var work = EntityManager.GetComponentData<LandfillOutwardConstructionWork>(site);
                try
                {
                    if (work.TerrainPending && !terrainRestored)
                    {
                        PauseForWrite();
                        PrepareGradeBatches();
                        var patches = m_GradeBatches.SelectMany(batch => LandfillOutwardTerrainPatch.Partition(batch.Cells)).ToArray();
                        int attempted = EntityManager.HasComponent<LandfillTerrainPatchJournal>(site)
                            ? EntityManager.GetComponentData<LandfillTerrainPatchJournal>(site).Attempted : patches.Length;
                        Require(attempted > 0 && attempted <= patches.Length, "The saved terrain patch journal is invalid.");
                        m_Patches = patches.Take(attempted).Reverse().ToArray();
                        m_PatchIndex = 0;
                        m_RollbackPreflight = true;
                        m_RollbackWritePending = false;
                        m_RollbackReason = reason;
                        m_RollbackWasFailure = failed;
                        StartPatch(Step.VerifyRollback);
                        return Report(site, "Checking the terrain patches before restoring the grade.", failed: false);
                    }
                    if (Alive(work.Surface) && !EntityManager.HasComponent<Temp>(work.Surface)) Delete(work.Surface);
                    if (EntityManager.HasBuffer<LandfillGradingWorkSurface>(site))
                    {
                        var staged = EntityManager.GetBuffer<LandfillGradingWorkSurface>(site, true).AsNativeArray().ToArray();
                        foreach (var surface in staged) Delete(surface.Surface);
                        EntityManager.RemoveComponent<LandfillGradingWorkSurface>(site);
                    }
                    LandfillClearedPlant.Apply(EntityManager, site, true);
                    RestoreStockVisibility();
                    EntityManager.RemoveComponent<LandfillTerrainPatchJournal>(site);
                    EntityManager.RemoveComponent<LandfillOutwardConstructionWork>(site);
                }
                catch (Exception error)
                {
                    return RollbackFailed(reason, error);
                }
            }
            Clear();
            return Report(site, reason, failed);
        }

        private void AdvanceRollback()
        {
            RequirePatchTime();
            var cells = m_Patches[m_PatchIndex];
            if (!TryReadPatch(cells, out var raw)) return;
            if (!m_RollbackPreflight && m_RollbackWritePending)
            {
                if (!TerrainMatches(cells, raw, restoring: true)) return;
                m_RollbackWritePending = false;
                ReleaseTexture();
            }
            else
            {
                var terrain = m_Terrain.GetHeightData(waitForPending: true);
                bool unchanged = TerrainMatches(cells, raw, restoring: true);
                var restore = new LandfillOutwardTerrainPatch(m_Terrain, terrain, cells, restore: true, baseline: raw);
                if (!m_RollbackPreflight && !unchanged)
                {
                    ReleaseTexture();
                    m_Texture = restore.Write(m_Terrain, m_Water, graded: false);
                    m_RollbackWritePending = true;
                    StartPatch(Step.VerifyRollback);
                    return;
                }
            }
            if (++m_PatchIndex < m_Patches.Length)
            {
                StartPatch(Step.VerifyRollback);
                return;
            }
            if (m_RollbackPreflight)
            {
                m_RollbackPreflight = false;
                m_PatchIndex = 0;
                StartPatch(Step.VerifyRollback);
                return;
            }
            Mod.log.Info($"PLAYER_GRADE_PATCH_ROLLBACK site={m_Site} patches={m_Patches.Length} verified=True");
            Cancel(m_RollbackReason, m_RollbackWasFailure, terrainRestored: true);
        }

        private string RollbackFailed(string reason, Exception error)
        {
            Mod.log.Warn(error.ToString());
            ReleaseTexture();
            ResumeAfterWrite();
            m_Step = Step.Recover;
            return Report(m_Site, $"{reason} Rollback paused. {error.Message.TrimEnd('.')}. Resolve the issue, then select Retry grading rollback.", failed: true);
        }

        private string Report(Entity site, string reason, bool failed)
        {
            m_ResultSite = site;
            m_Result = reason;
            Mod.log.Info($"PLAYER OUTWARD WORK site={site} {reason}");
            World.GetExistingSystemManaged<LandfillLifecycleUISystem>()?.ReportTimedPreparationFailure(site, reason, failed);
            return reason;
        }

        private bool Alive(Entity entity) => entity != Entity.Null && EntityManager.Exists(entity) &&
            !EntityManager.HasComponent<Deleted>(entity);

        private void Delete(Entity entity)
        {
            if (Alive(entity)) EntityManager.AddComponent<Deleted>(entity);
        }

        private void RetireTool()
        {
            if (m_Definition != Entity.Null) Delete(m_Definition);
            m_Definition = Entity.Null;
            if (m_Tools.activeTool == m_Tool && m_Step != Step.Wait && m_Step != Step.Survey)
            {
                m_Tool.Next = ApplyMode.None;
                m_Tools.activeTool = World.GetOrCreateSystemManaged<DefaultToolSystem>();
            }
        }

        private void Clear()
        {
            m_FenceWaitUntil=0;
            m_Preparation?.ForgetPendingPark(m_Site);
            m_Clearance=null; m_ClearanceApproved=false;
            RetireTool();
            ReleaseTexture();
            ResumeAfterWrite();
            m_AppliedPatch = null;
            m_GradeBatches = null;
            m_GradeBatch = m_PatchIndex = m_AttemptedPatches = 0;
            m_Patches = null;
            m_PatchRead = null;
            m_Step = Step.Wait;
            m_Site = Entity.Null;
        }

        private void ReleaseTexture()
        {
            if (m_Texture != null) UnityEngine.Object.Destroy(m_Texture);
            m_Texture = null;
        }

        private static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }
    }
}
