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
        private Entity m_ParkMeasureSite;
        private int m_ParkMeasureDelay;
        private void CheckParkFillHeights()
        {
            if(m_ParkMeasureDelay<=0||--m_ParkMeasureDelay!=0)return;
            try{
                if(!EntityManager.Exists(m_ParkMeasureSite))return;
                var map=m_Surface.ReadParkHeightmap(m_ParkMeasureSite);
                if(map==null)return;
                var grid=World.GetExistingSystemManaged<TerrainSystem>().GetHeightData(waitForPending:true);
                if(!grid.isCreated||math.any(grid.scale!=map.Header.Scale)||math.any(grid.offset!=map.Header.Offset))return;
                var raised=map.Levels.Where(p=>p.Conversion>p.Cap).ToArray();
                if(raised.Length==0)return;
                int level=raised.GroupBy(p=>p.Conversion).OrderByDescending(g=>g.Count()).First().Key;
                float Live(int2 pixel){
                    var p=(float2)pixel/grid.scale.xz-grid.offset.xz;
                    return TerrainUtils.SampleHeight(ref grid,new float3(p.x,0,p.y));
                }
                var live=map.Levels.ToDictionary(p=>p.Pixel,p=>Live(p.Pixel));
                float low=float.MaxValue,high=float.MinValue,peak=0,error=0;
                int flat=0,over=0;
                foreach(var p in raised){
                    float y=live[p.Pixel];
                    error=math.max(error,math.abs(y-(p.Conversion/grid.scale.y-grid.offset.y)));
                    if(p.Conversion==level){flat++;low=math.min(low,y);high=math.max(high,y);}
                    for(int z=-1;z<=1;z++)for(int x=-1;x<=1;x++){
                        if(x==0&&z==0)continue;
                        var q=p.Pixel+new int2(x,z);
                        if(!live.TryGetValue(q,out float h))h=Live(q);
                        float slope=(y-h)/math.length(new float2(x,z)/grid.scale.xz);
                        peak=math.max(peak,slope);
                        if(slope>.2501f)over++;
                    }
                }
                Mod.log.Info($"PARK_FILL_LIVE plateauSamples={flat} min={low:F3} max={high:F3} maxDownPct={peak*100:F2} over25={over} maxError={error:F3}");
            }catch(Exception ex){Mod.log.Warn("PARK_FILL_LIVE "+ex.Message);}
        }

        internal string ParkFill(Entity site,int mode)
        {
            if(mode<1||mode>11||(mode>=8&&mode!=10&&mode!=11&&!LandfillSurfacePrototype.ParkFenceTemplates.ContainsKey(mode)) || World.GetExistingSystemManaged<SimulationSystem>().selectedSpeed!=0)
                return "Pause the city before testing Parks terrain.";
            var em=EntityManager;
            if(m_Closure.GetPhase(site)!=LandfillLifecyclePhase.Closed||m_Surface.Busy||
               em.HasComponent<LandfillResetApproval>(site)||em.HasComponent<LandfillRegradeWork>(site)||
               em.HasComponent<LandfillConversionWork>(site)||em.HasComponent<LandfillConversionState>(site))
                return "Select a closed, unconverted site with no active work.";
            var patches=new List<LandfillOutwardTerrainPatch>();
            var system=World.GetExistingSystemManaged<TerrainSystem>();
            var water=World.GetExistingSystemManaged<WaterSystem>();
            int attempted=0;
            try{
                var map=m_Surface.ReadParkHeightmap(site);
                if(map==null)return "No completed cap height record for this site.";
                var h=map.Header;
                if(mode>5)return m_Surface.ParkRailTool(site,map,mode);
                bool reset=mode==5;
                var grid=system.GetHeightData(waitForPending:true);
                if(!grid.isCreated||math.any(grid.scale!=h.Scale)||math.any(grid.offset!=h.Offset))return "Terrain grid changed.";
                var mounts=new List<(float2 center,float radius)>();
                if(em.HasBuffer<LandfillGradingMound>(site))
                    foreach(var m in em.GetBuffer<LandfillGradingMound>(site,true))
                        mounts.Add((m.Center+h.Offset.xz,m.Radius));
                var spreadTop=new HashSet<int2>();
                if(mode==2 && em.HasBuffer<LandfillSpreadTop>(site))
                    foreach(var sample in em.GetBuffer<LandfillSpreadTop>(site,true))spreadTop.Add(sample.Pixel);
                var q=reset ? new ParkEarthworks.Quote{Levels=(ParkTerrainLevel[])map.Levels.Clone()} :
                    ParkEarthworks.Calculate(map.Levels,h.Scale,ParkEarthworks.Shape.RollingHills,tool:mode,mounds:mounts.ToArray(),spreadTop:spreadTop);
                if(spreadTop.Count>0){
                    int matched=0,changed=0;
                    for(int i=0;i<map.Levels.Length;i++)if(spreadTop.Contains(map.Levels[i].Pixel)){
                        matched++;
                        if(map.Levels[i].Conversion!=q.Levels[i].Conversion)changed++;
                    }
                    Mod.log.Info($"PARK_SPREAD_PROTECTION matched={matched}/{spreadTop.Count} changed={changed}");
                    if(changed!=0||matched!=spreadTop.Count)return "Fill stopped. The uniform plateau no longer matches the cap record.";
                }
                if(!q.Available)return q.Reason;
                var edits=new List<LandfillOutwardGradeCell>();
                for(int i=0;i<map.Levels.Length;i++){
                    var v=map.Levels[i];
                    var p=(float2)v.Pixel/h.Scale.xz-h.Offset.xz;
                    if(math.abs(TerrainUtils.SampleHeight(ref grid,new float3(p.x,0,p.y))-(v.Conversion/h.Scale.y-h.Offset.y))>.08f)
                        return "Live terrain differs from the saved conversion surface. No fill applied.";
                    if(reset)q.Levels[i].Conversion=v.Cap;
                    int rise=q.Levels[i].Conversion-v.Conversion;
                    if(reset && (rise>0 || rise!=0 && v.Block!=0))return "Invalid cap baseline. Reset cancelled.";
                    if(rise!=0)edits.Add(new LandfillOutwardGradeCell{Pixel=v.Pixel,Units=rise});
                }
                if(edits.Count==0)return reset?"No Parks fill to remove.":"No additional fill fits this site and the protected slopes.";
                var raw=LandfillOutwardTerrainPatch.ReadCells(system,edits.Select(c=>c.Pixel));
                foreach(var group in LandfillOutwardTerrainPatch.Partition(edits)){
                    for(int i=0;i<group.Length;i++)group[i].RawBefore=raw[group[i].Pixel];
                    patches.Add(new LandfillOutwardTerrainPatch(system,grid,group));
                }
                bool capture=mode==2||mode==3;
                if(capture&&!em.HasBuffer<LandfillLowFillSample>(site))em.AddBuffer<LandfillLowFillSample>(site);
                if(capture)em.GetBuffer<LandfillLowFillSample>(site).EnsureCapacity(q.Levels.Length);
                foreach(var patch in patches){
                    attempted++;
                    UnityEngine.Object.Destroy(patch.Write(system,water,true));
                    if(!LandfillOutwardTerrainPatch.ReadBase(system,patch.Min,patch.Size).SequenceEqual(patch.After))
                        throw new InvalidOperationException("Terrain write verification failed.");
                }
                if(!m_Surface.SaveParkConversionDesign(site,q,reset))throw new InvalidOperationException("The conversion record changed.");
                if(capture||reset&&em.HasBuffer<LandfillLowFillSample>(site)){
                    var snapshot=em.GetBuffer<LandfillLowFillSample>(site);
                    snapshot.Clear();
                    if(capture)foreach(var row in q.Levels)snapshot.Add(new LandfillLowFillSample{
                        Revision=row.Revision,Pixel=row.Pixel,Height=row.Conversion});
                }
                m_ParkMeasureSite=site;
                m_ParkMeasureDelay=mode==2||mode==3?8:0;
                Mod.log.Info($"PARK_TEST site={site} mode={mode} samples={edits.Count} fill={q.SoilM3:F1} order={q.OrderM3:F1}");
                if(reset)return $"Removed Parks soil from {edits.Count} samples. Restored the capped surface.";
                return $"Raised {edits.Count} samples. Added {q.SoilM3:F1} cubic m of soil. Estimated loose delivery {q.OrderM3:F1} cubic m.";
            }catch(Exception ex){
                while(attempted>0)UnityEngine.Object.Destroy(patches[--attempted].Write(system,water,false));
                Mod.log.Warn("PARK_TEST "+ex);
                return ex.Message;
            }
        }
    }
}
