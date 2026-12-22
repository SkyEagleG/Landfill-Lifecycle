using System;
using System.Collections.Generic;
using System.Linq;
using Game.Simulation;
using Unity.Entities;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    public sealed partial class LandfillPreparationSystem
    {
        private static bool IsIsolatedCut(LandfillOutwardGradeCell c, LandfillPreparationDraft draft,
            float2[] ring, float3 scale, float3 offset)
        {
            int i=c.Operation-1, count=ring.Length;
            if(i<0 || i>=count || draft.Choices.Length!=count*3 || (draft.Choices[3*i]!=4 && draft.Choices[3*i]!=3) || c.Units>=-1) return false;
            var p=(float2)c.Pixel/scale.xz-offset.xz;
            float guard=math.length(1f/scale.xz);
            int end=(i+1)%count;
            var axis=math.normalizesafe(ring[end]-ring[i]);
            float from=math.dot(p-ring[i],axis), to=math.dot(ring[end]-p,axis);
            if(from<guard || to<guard || !LandfillOutwardCornerGrade.InsideRing(ring,p))return false;
            return (from<=42 && draft.Choices[3*((i+count-1)%count)]==0) ||
                   (to<=42 && draft.Choices[3*end]==0);
        }

        // Explicit Development action only. Do not migrate or sculpt terrain at load.
        internal void RepairHybridBank(Entity site)
        {
            m_RegradeResultSite=site;
            try { m_RegradeResult=RepairClosedBank(site); }
            catch(Exception ex){ m_RegradeResult=ex.Message;Mod.log.Warn("BANK_REPAIR "+ex); }
            Mod.log.Info($"BANK_REPAIR site={site} {m_RegradeResult}");
        }

        private Entity m_BankCheck;
        private double m_BankCheckAt;
        internal void CheckRepairedBank()
        {
            if(m_BankCheck==Entity.Null||UnityEngine.Time.realtimeSinceStartupAsDouble<m_BankCheckAt)return;
            var site=m_BankCheck;
            m_BankCheck=Entity.Null;
            if(!EntityManager.Exists(site))return;
            var map=m_Surface.ReadParkHeightmap(site);
            if(map==null)return;
            var grid=World.GetExistingSystemManaged<TerrainSystem>().GetHeightData(waitForPending:true);
            if(!grid.isCreated)return;
            float max=0;
            foreach(var v in map.Levels){
                float2 p=(float2)v.Pixel/map.Header.Scale.xz-map.Header.Offset.xz;
                float z=TerrainUtils.SampleHeight(ref grid,new float3(p.x,0,p.y));
                max=math.max(max,math.abs(z-(v.Cap/map.Header.Scale.y-map.Header.Offset.y)));
            }
            Mod.log.Info($"BANK_VERIFY samples={map.Levels.Length} liveMaxErrorM={max:F5}");
            if(max>.04f && m_RegradeResultSite==site)
                m_RegradeResult="The surface has not matched the repair. Reload without saving.";
        }

        private string RepairClosedBank(Entity site)
        {
            var em=EntityManager;
            if(World.GetExistingSystemManaged<SimulationSystem>().selectedSpeed!=0)return "Pause the city first.";
            if(m_Closure.GetPhase(site)!=LandfillLifecyclePhase.Closed || m_Surface.Busy ||
               em.HasComponent<LandfillResetApproval>(site)||em.HasComponent<LandfillRegradeWork>(site)||
               em.HasComponent<LandfillConversionWork>(site)||em.HasComponent<LandfillConversionState>(site)||
               !em.HasComponent<LandfillPreparationDraft>(site)||!TryRead(site,out var project))
                return "Select a closed, unconverted landfill with a recorded Hybrid or Inward grade.";
            string blocked=RecordedGradeBlocker(site,project,false);
            if(blocked.Length!=0)return blocked;
            var map=m_Surface.ReadParkHeightmap(site);
            if(map==null || map.Levels.Any(p=>p.Conversion!=p.Cap))return "Missing cap record or conversion already designed.";
            var ring=ReadGradingFootprint(em.GetBuffer<LandfillPreparationOutline>(site,true));
            var draft=em.GetComponentData<LandfillPreparationDraft>(site);
            var system=World.GetExistingSystemManaged<TerrainSystem>();
            var grid=system.GetHeightData(waitForPending:true);
            var h=map.Header;
            if(!grid.isCreated||math.any(grid.scale!=h.Scale)||math.any(grid.offset!=h.Offset))return "Terrain grid changed.";
            var history=GradeHistory(site);
            var props=map.Grades.ToDictionary(s=>s.Pixel);
            var cells=map.Grades.Select(s=>new LandfillOutwardGradeCell{Pixel=s.Pixel,Operation=s.Operation,
                RawBefore=s.Before,Height=s.Before/h.Scale.y-h.Offset.y,Units=s.After-s.Before}).ToArray();
            float guard=math.length(1f/h.Scale.xz);
            bool Eligible(LandfillOutwardGradeCell c)
            {
                if(!IsIsolatedCut(c,draft,ring,h.Scale,h.Offset)||!history.ContainsKey(c.Pixel)||
                    props[c.Pixel].Restrictions!=0)return false;
                float2 p=(float2)c.Pixel/h.Scale.xz-h.Offset.xz;
                if(em.HasBuffer<LandfillGradingMound>(site))
                    foreach(var m in em.GetBuffer<LandfillGradingMound>(site,true))
                        if(math.distance(p,m.Center)<=m.Radius+guard)return false;
                return CrossSteps.All(d=>props.TryGetValue(c.Pixel+d,out var n)&&n.Operation==c.Operation&&n.Restrictions==0);
            }
            LandfillBankFairing.Apply(cells,ring,new List<LandfillCornerFinish>(),h.Scale,h.Offset,Eligible,.75);
            var edits=new List<LandfillOutwardGradeCell>();
            for(int i=0;i<cells.Length;i++)
            {
                var s=map.Grades[i];var v=map.Levels[i];
                int change=s.Before+cells[i].Units-s.After;
                if(change==0)continue;
                var record=history[s.Pixel];
                if(v.Cap!=s.After||record.Committed+change<0||record.Committed+change>65535||
                   v.Cap+change<0||v.Cap+change>65535)return "The cap and original grading record disagree.";
                foreach(var d in CrossSteps.Append(int2.zero)){
                    var point=(float2)(s.Pixel+d)/h.Scale.xz-h.Offset.xz;
                    float live=TerrainUtils.SampleHeight(ref grid,new float3(point.x,0,point.y));
                    if(math.abs(live-(props[s.Pixel+d].After/h.Scale.y-h.Offset.y))>.04f)return "Live terrain has changed near the bank.";
                }
                edits.Add(new LandfillOutwardGradeCell{Pixel=s.Pixel,RawBefore=record.Committed,Units=change});
                // The raw bed excludes native landfill fill. Use the same change
                // for both layers, never the bed elevation as the visible height.
                record.Committed=(ushort)(record.Committed+change);
                s.After=v.Cap=v.Conversion=(ushort)(v.Cap+change);
                history[s.Pixel]=record;map.Levels[i]=v;map.Grades[i]=s;
            }
            if(edits.Count==0)return "No eligible Hybrid or Inward cut ends need smoothing.";
            if(edits.Sum(c=>c.Units)!=0)return "The repair volume did not balance.";
            foreach(var s in map.Grades)props[s.Pixel]=s;
            var patches=LandfillOutwardTerrainPatch.Partition(edits).Select(group=>
                new LandfillOutwardTerrainPatch(system,grid,group)).ToArray();
            var water=World.GetExistingSystemManaged<WaterSystem>();
            int attempted=0;
            try{
                foreach(var patch in patches){
                    attempted++;
                    UnityEngine.Object.Destroy(patch.Write(system,water,true));
                    if(!LandfillOutwardTerrainPatch.ReadBase(system,patch.Min,patch.Size).SequenceEqual(patch.After))
                        throw new InvalidOperationException("Terrain verification failed.");
                }
            }catch{
                while(attempted>0)UnityEngine.Object.Destroy(patches[--attempted].Write(system,water,false));
                throw;
            }
            var grades=em.GetBuffer<LandfillParkSample>(site);
            var levels=em.GetBuffer<ParkTerrainLevel>(site);
            for(int i=0;i<cells.Length;i++){
                var s=map.Grades[i];var k=s.Pixel;
                if(props.TryGetValue(k-new int2(1,0),out var a)&&props.TryGetValue(k+new int2(1,0),out var b)&&
                   props.TryGetValue(k-new int2(0,1),out var c)&&props.TryGetValue(k+new int2(0,1),out var d))
                    s.GradePercent=50f*math.length(new float2(b.After-a.After,d.After-c.After)*h.Scale.xz)/h.Scale.y;
                grades[h.Samples.x+i]=s;levels[i]=map.Levels[i];
            }
            SaveGradeHistory(site,history.Values);
            m_BankCheck=site;
            m_BankCheckAt=UnityEngine.Time.realtimeSinceStartupAsDouble+3;
            return $"Smoothed {edits.Count} bank samples. Net waste change 0. Original heights preserved.";
        }
    }
}
