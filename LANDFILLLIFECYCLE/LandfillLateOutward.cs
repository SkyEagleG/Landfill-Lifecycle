using System;
using System.Linq;
using System.Collections.Generic;
using Colossal.Serialization.Entities;
using Game.Simulation;
using Game.Common;
using Game.Prefabs;
using Game.Rendering;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    // Keep the first closure heights separately from later permanent cap additions.
    [InternalBufferCapacity(0)]
    public struct LateBankCell : IBufferElementData, ISerializable
    {
        internal int Revision,Edge,Ratio;
        internal int2 Pixel;
        internal ushort Original,Finished;
        public void Serialize<T>(T w) where T:IWriter
        {w.Write(Revision);w.Write(Edge);w.Write(Ratio);w.Write(Pixel);w.Write(Original);w.Write(Finished);}
        public void Deserialize<T>(T r) where T:IReader
        {r.Read(out Revision);r.Read(out Edge);r.Read(out Ratio);r.Read(out Pixel);r.Read(out Original);r.Read(out Finished);}
    }

    public struct LateWorkPart : IComponentData, ISerializable
    {
        public bool Rail;
        public void Serialize<T>(T w) where T:IWriter => w.Write(Rail);
        public void Deserialize<T>(T r) where T:IReader => r.Read(out Rail);
    }

    public partial class LandfillSurfacePrototype
    {
        internal void LateWorkStage(Entity site,int stage)
        {
            if(stage==0){
                var area=Source(site);int clipped=0;
                if(PendingApron==null)return;
                var selected=new HashSet<Entity>();
                PrepareApron(site,area,PendingApron,selected);
                foreach(var lane in selected){
                    if(!Live(lane)||!EM.HasComponent<Owner>(lane)||EM.GetComponentData<Owner>(lane).m_Owner!=area||
                       !EM.HasComponent<LandfillRailStyle>(lane)||EM.HasComponent<Hidden>(lane))continue;
                    if(EM.HasComponent<Overridden>(lane))continue;
                    EM.AddComponentData(lane,new LateWorkPart{Rail=true});
                    ClipLateRail(lane,true);clipped++;
                    EM.AddComponent<Hidden>(lane);
                    EM.AddComponent<BatchesUpdated>(lane);
                }
                Mod.log.Info($"LATE_HIDE panels={clipped}");Require(clipped>0&&clipped==selected.Count,"Some selected panels could not be removed.");
            }
            if(stage>=3){
                using var q=EM.CreateEntityQuery(ComponentType.ReadOnly<LateWorkPart>(),ComponentType.Exclude<Deleted>());
                using var parts=q.ToEntityArray(Allocator.Temp);
                
                var restored=new HashSet<Entity>();
                foreach(var p in parts){
                    if(site!=Entity.Null&&(!EM.HasComponent<Owner>(p)||EM.GetComponentData<Owner>(p).m_Owner!=Source(site)))continue;
                    if(EM.GetComponentData<LateWorkPart>(p).Rail){
                        if(stage==3)continue;
                        restored.Add(p);
                        ClipLateRail(p,false);
                        EM.RemoveComponent<Hidden>(p);
                    }else{
                        continue;
                    }
                    EM.AddComponent<Updated>(p);EM.AddComponent<BatchesUpdated>(p);EM.RemoveComponent<LateWorkPart>(p);
                }
                if(stage==5&&restored.Count>0){
                    var style=ResolveParkFence(9);
                    Require(style!=Entity.Null,"Tall wood is unavailable.");
                    var area=Source(site);
                    SetClosureRail(area,style,restored);
                    FitParkPanels(area,style,restored);
                    int matches=restored.Count(l=>EM.GetComponentData<PrefabRef>(l).m_Prefab==style);
                    Mod.log.Info($"LATE_WOOD selected={restored.Count} tall={matches}");
                    Require(matches==restored.Count,"Check the selected fence panels.");
                }
                if(stage!=5)PendingApron=null;
            }
        }
        internal Entity LateMainCover(Entity site)=>LateCover(site);
        internal HashSet<Entity> LateRailIds(Entity area)=>ParkRails(area);
        internal HashSet<int2> RailFootprint(LandfillParkRevision h)
        {
            var result=new HashSet<int2>();
            var lanes=ParkRails(h.Area);
            if(EM.HasBuffer<ParkGuardPanel>(h.Area))
                foreach(var g in EM.GetBuffer<ParkGuardPanel>(h.Area,true))lanes.Add(g.Lane);
            foreach(var lane in lanes){
                if(!Live(lane)||!EM.HasComponent<Game.Net.Curve>(lane))continue;
                var b=EM.GetComponentData<Game.Net.Curve>(lane).m_Bezier;
                int steps=math.max(1,(int)math.ceil(Colossal.Mathematics.MathUtils.Length(b)*2));
                for(int k=0;k<=steps;k++){
                    var p=(Colossal.Mathematics.MathUtils.Position(b,k/(float)steps).xz+h.Offset.xz)*h.Scale.xz;
                    int2 q=(int2)math.floor(p);
                    result.Add(q);result.Add(q+new int2(1,0));result.Add(q+new int2(0,1));result.Add(q+1);
                }
            }
            return result;
        }
    }

    public sealed partial class LandfillPreparationSystem
    {
        private Entity lateSite;
        private int lateEdge,lateRatio,lateRevision;
        private List<LateBankCell> lateQuote;
        private List<PlatFeature> lateSurvey;
        internal int[] LateTimes;
        internal int LateGrassArea;
        internal int LateLoose,LatePlaced;
        internal string LateProbe(Entity site,int edge,string spans){
            var keep=lateQuote;
            try{return LateBank(site,edge,0,spans);}finally{lateQuote=keep;}
        }
        internal string LateBank(Entity site,int number,int signedRatio,string sections,bool confirm=false)
        {
            var em=EntityManager;
            bool apply=signedRatio<0;
            bool list=signedRatio==0;
            int ratio=list?10:math.abs(signedRatio),e=number-1;
            var prior=lateQuote;lateQuote=null;
            if(World.GetExistingSystemManaged<SimulationSystem>().selectedSpeed!=0)return "Pause the city and survey again.";
            if(em.HasComponent<LateParkPending>(site))return "Finish updating the Parks record before grading again.";
            if(m_Closure.GetPhase(site)!=LandfillLifecyclePhase.Closed||m_Surface.Busy||
                em.HasComponent<LandfillResetApproval>(site)||em.HasComponent<LandfillRegradeWork>(site)||
                em.HasComponent<LandfillConversionWork>(site)||em.HasComponent<LandfillConversionState>(site))
                return "Select a closed, unconverted landfill with no work in progress.";
            var map=m_Surface.ReadParkHeightmap(site);
            if(map==null)return "Missing completed cap heights.";
            var h=map.Header;
            if(m_PlatSite!=site||m_PlatScan!=null||m_OutwardSurveyFeatures==null||
                !SurveyOutlineMatches(site,h.Area))return "Survey the closed site again before checking an edge.";
            var paths=em.GetBuffer<LandfillParkPath>(site,true);
            var ring=new List<float2>();
            for(int i=h.Paths.x;i<h.Paths.x+h.Paths.y;i++)if(paths[i].Kind==0)ring.Add(paths[i].Point);
            var bytes=em.GetBuffer<LandfillParkChoice>(site,true);
            var text=new System.Text.StringBuilder();
            for(int i=h.Plan.x;i<h.Plan.x+h.Plan.y;i++)text.Append((char)bytes[i].Value);
            string plan=text.ToString();
            var codes=plan.Split('|','~')[0].Split(':').Last().Split(',');
            int n=ring.Count;
            if(n<3||e<0||e>=n||ratio<2||ratio>10||codes.Length!=3*n||plan!=ReadGradingDraft(site))
                return "The closure record and selected plan do not match.";
            var nodes=em.GetBuffer<LandfillPreparationOutline>(site,true);
            if(nodes.Length!=n)return "Survey and closure edge counts differ. No changes applied.";
            for(int i=0;i<n;i++)
                if(math.distancesq(nodes[i].Position.xz,ring[i])>.0001f)
                    return "Edge numbering differs from the closed site. No changes applied.";
            float2 Side(int i)=>ring[(i+1)%n]-ring[i];
            bool Bend(int i,int j)=>math.max(math.length(Side(i)),math.length(Side(j)))<=16 &&
                math.dot(math.normalizesafe(Side(i)),math.normalizesafe(Side(j)))>=.7660444f;
            if((codes[e*3]!="0"&&codes[e*3]!="2")||Bend((e+n-1)%n,e)||Bend(e,(e+1)%n))
                return "Only individual As-is or Outward banks may be changed.";
            if(map.Levels.Any(v=>v.Conversion!=v.Cap))return "Reset Parks soil first. Existing conversion heights are protected.";
            var gridSystem=World.GetExistingSystemManaged<TerrainSystem>();
            var grid=gridSystem.GetHeightData(waitForPending:true);
            if(!grid.isCreated||math.any(grid.scale!=h.Scale)||math.any(grid.offset!=h.Offset))return "Terrain grid changed.";
            int priorRatio=codes[e*3]=="2"?DraftRatio(int.Parse(codes[e*3+1])):0;
            var original=new Dictionary<int2,ushort>();
            if(em.HasBuffer<LateBankCell>(site))foreach(var r in em.GetBuffer<LateBankCell>(site,true))
                if(r.Revision==h.Revision){
                    if(r.Edge==number)priorRatio=math.max(priorRatio,r.Ratio);
                    if(!original.ContainsKey(r.Pixel))original.Add(r.Pixel,r.Original);
                }
            if(priorRatio>=10)return "This edge already has the shallowest supported grade (1:10).";
            if(ratio<=priorRatio)return $"Choose a shallower grade than 1:{priorRatio}.";
            var fenceMask=m_Surface.RailFootprint(h);var locked=new HashSet<int2>();
            if(em.HasBuffer<LandfillSpreadTop>(site))foreach(var s in em.GetBuffer<LandfillSpreadTop>(site,true))locked.Add(s.Pixel);
            var features=m_OutwardSurveyFeatures.Where(f=>f.Kind!=PlatKind.SiteFence &&
                !(f.Kind==PlatKind.Parcel&&f.Source==h.Area)).ToArray();
            float winding=0;
            for(int i=0;i<n;i++)winding+=ring[i].x*Side(i).y-ring[i].y*Side(i).x;
            float len=math.length(Side(e));
            if(len<4)return "Too little straight bank for an independent slope.";
            int stations=(int)math.ceil(len/8f);
            var usable=new bool[11,stations];
            foreach(string span in sections.Split(';')){
                var fields=span.Split(',');
                if(fields.Length!=3||!int.TryParse(fields[0],out int slope)||!int.TryParse(fields[1],out int lo)||
                    !int.TryParse(fields[2],out int hi)||slope<2||slope>10||lo<0||hi>stations||hi<=lo)continue;
                for(int s=lo;s<hi;s++)usable[slope,s]=true;
            }
            if(sections.Length==0)return $"Edge {number} has no clear 16 m outward section after survey and corner checks.";
            var along=Side(e)/len;
            var outward=new float2(along.y,-along.x)*math.sign(winding);
            var index=new Dictionary<int2,int>();
            int startRatio=list?math.max(2,priorRatio+1):ratio;
            var targets=new Dictionary<int2,int>[11];
            for(int r=startRatio;r<=ratio;r++)targets[r]=new Dictionary<int2,int>();
            var heights=new Dictionary<int2,ushort>();
            float2 Pos(int2 p)=>(float2)p/h.Scale.xz-h.Offset.xz;
            for(int i=0;i<map.Levels.Length;i++){
                var v=map.Levels[i];index[v.Pixel]=i;
                heights[v.Pixel]=original.TryGetValue(v.Pixel,out ushort z)?z:v.Cap;
            }
            float step=1/math.cmax(h.Scale.xz);
            int existing=map.Levels.Length;
            var aprons=new LateApron[11];
            if(priorRatio==0 && sections.Length>0 && em.GetBuffer<LandfillParkSample>(site,true).Length==h.Samples.x+h.Samples.y){
                var waterGrid=World.GetExistingSystemManaged<WaterSystem>().GetSurfaceData(out var ready);
                ready.Complete();
                var lv=map.Levels.ToList();var grades=map.Grades.ToList();
                var local=features.Where(f=>PlatReceiverIntersects(f,ring[e]+along*(len*.5f),len+120)).ToArray();
                float Height(float2 p)=>TerrainUtils.SampleHeight(ref grid,new float3(p.x,0,p.y));
                for(int r=startRatio;r<=ratio;r++){
                    int a=0,b=0;
                    for(int t=0;t<stations;){
                        if(!usable[r,t]){t++;continue;}
                        int s=t++;while(t<stations&&usable[r,t])t++;
                        if(t-s>b-a){a=s;b=t;}
                    }
                    float lo=len*a/stations+step,hi=len*b/stations-step;
                    if(hi-lo<16f+4*step)continue;
                    var apron=new LateApron{Origin=ring[e],Along=along,Normal=outward,Start=lo,End=hi};
                    float depth=0;
                    for(float x=lo+step;x<hi;x+=2*step){
                        float toe=Height(apron.Point(x,step*2));
                        for(float y=-24;y<=0;y+=step)
                            depth=math.max(depth,(Height(apron.Point(x,y))-toe)*r+y);
                    }
                    // Use the normal outward crest and toe fit where the capped profile still has a measurable break.
                    // Cache each cross section since the solver revisits heights during toe fitting.
                    int count=(int)math.ceil((hi-lo)/8);
                    apron.Profiles=new (double Station,LandfillOutwardCornerGrade.OutwardProfile Fit)[count+1];
                    for(int s=0;s<=count;s++){
                        float station=math.lerp(lo,hi,s/(float)count);
                        var line=new float[129];
                        for(int k=0;k<line.Length;k++)line[k]=Height(apron.Point(station,64-k));
                        double Read(double distance){
                            if(distance< -64||distance>64)return double.NaN;
                            int k=math.min(127,(int)math.floor(distance+64));
                            return math.lerp(line[k],line[k+1],(float)(distance+64-k));
                        }
                        var fit=LandfillOutwardCornerGrade.FitOutwardProfile(Read,1d/r,false);
                        apron.Profiles[s]=(station,fit);
                        if(fit!=null&&fit.Cut<=.01)depth=math.max(depth,(float)-fit.Toe);
                    }
                    apron.Depth=math.min(56f,math.max(4*step,depth+step));
                    bool clear=true;
                    for(float x=lo;x<=hi&&clear;x+=step*.5f)
                    for(float y=0;y<=apron.Width(x)+step;y+=step*.5f){
                        var pos=apron.Point(x,y);
                        if(WaterUtils.SampleDepth(ref waterGrid,new float3(pos.x,0,pos.y))>.04f||
                           local.Any(f=>PlatReceiverIntersects(f,pos,step))){
                            clear=false;break;
                        }
                    }
                    if(!clear)continue;
                    aprons[r]=apron;
                    for(float x=lo-step*2;x<=hi+step*2;x+=step*.5f)
                    for(float y=0;y<=apron.Width(x)+step*4;y+=step*.5f){
                        var pixel=(int2)math.round((apron.Point(x,y)+h.Offset.xz)*h.Scale.xz);
                        if(index.ContainsKey(pixel)||apron.Y(Pos(pixel))<0)continue;
                        ushort z=(ushort)math.clamp(math.round((Height(Pos(pixel))+h.Offset.y)*h.Scale.y),0,65535);
                        index.Add(pixel,lv.Count);heights.Add(pixel,z);
                        lv.Add(new ParkTerrainLevel{Revision=h.Revision,Pixel=pixel,Cap=z,Conversion=z,Before=z});
                        grades.Add(new LandfillParkSample{Pixel=pixel,Before=z,After=z,GradePercent=-1});
                    }
                }
                map.Levels=lv.ToArray();map.Grades=grades.ToArray();
            }
            int stale=0,rail=0,otherGrade=0,outside=0,blocked=0,flat=0,obstacle=0,nearer=0;
            int released=0;
            var profile=new int[11];
            for(int i=0;i<map.Levels.Length;i++){
                var v=map.Levels[i];var p=Pos(v.Pixel);
                float x=math.dot(p-ring[e],along),y=math.dot(p-ring[e],outward);
                if(x<step||x>len-step||y< -24)continue;
                if(y>=0)outside++;
                bool atFence=fenceMask.Contains(v.Pixel);
                if(atFence&&(priorRatio!=0||math.abs(y)>2*step)){rail++;continue;}
                // The old boundary is no longer a fixed tie-in where the site's own
                // rail moves. Keep every other restriction, including access.
                bool ownRail=v.Block==(1<<(int)PlatKind.SiteFence)&&priorRatio==0&&math.abs(y)<=2*step;
                if((v.Block!=0&&!ownRail)||locked.Contains(v.Pixel)){blocked++;continue;}
                if(ownRail)released++;
                int owner=map.Grades[i].Operation;
                if(owner!=0&&owner!=number){otherGrade++;continue;}
                bool other=false;
                for(int j=0;j<n;j++)if(j!=e){
                    var d=Side(j);var u=p-ring[j];
                    if(math.lengthsq(u-d*math.saturate(math.dot(u,d)/math.max(.001f,math.lengthsq(d))))<=y*y){other=true;break;}
                }
                if(other){nearer++;continue;}
                float live=TerrainUtils.SampleHeight(ref grid,new float3(p.x,0,p.y));
                if(math.abs(live-(v.Cap/h.Scale.y-h.Offset.y))>.08f){stale++;continue;}
                // Follow this normal inward to the measured crest. Stop at a gap or any other operation.
                int first=11;
                for(int r=startRatio;r<=ratio;r++)profile[r]=v.Cap;
                for(float run=step;run<=y+24;run+=step){
                    var src=(int2)math.round((p-outward*run+h.Offset.xz)*h.Scale.xz);
                    if(!index.TryGetValue(src,out int k))break;
                    var op=map.Grades[k].Operation;
                    if(op!=0&&op!=number)break;
                    float dist=math.distance(p,Pos(src));
                    for(int r=startRatio;r<=ratio;r++)
                        profile[r]=math.max(profile[r],heights[src]-(int)math.ceil(dist*h.Scale.y/r));
                    int delta=heights[src]-v.Cap;
                    if(delta>1 && dist>step*1.5f)
                        first=math.min(first,(int)math.ceil(dist*h.Scale.y/(delta-1)));
                }
                if(first>ratio||profile[ratio]<=v.Cap){flat++;continue;}
                if(features.Any(f=>PlatReceiverIntersects(f,p,step))){obstacle++;continue;}
                for(int r=math.max(first,startRatio);r<=ratio;r++)
                    if((i<existing&&!atFence&&!ownRail||aprons[r]!=null&&aprons[r].Width(x)>math.max(0,y)+step) &&
                       profile[r]>v.Cap&&usable[r,math.clamp((int)(x*stations/len),0,stations-1)]){
                        int target=profile[r];
                        var bank=aprons[r];
                        if(bank!=null){
                            double baseline=v.Cap/h.Scale.y-h.Offset.y;
                            var fitted=LandfillOutwardCornerGrade.SampleOutwardProfiles(bank.Profiles,x,-y,baseline);
                            if(fitted.Fits&&fitted.OnSlope)target=(int)math.round((fitted.Height+h.Offset.y)*h.Scale.y);
                            target=v.Cap+(int)math.round((target-v.Cap)*bank.Blend(x));
                        }
                        if(target>v.Cap)targets[r][v.Pixel]=math.min(65535,target);
                    }
            }
            Mod.log.Info($"LATE_SPACE edge={number} length={len:F1} outside={outside} fence={rail} releasedSiteFence={released} protected={blocked} grade={otherGrade} nearer={nearer} noRise={flat} obstacles={obstacle} sections={sections}");
            if(stale>0)return "Live bank differs from the closed record. No changes applied.";
            // Require a useful length of connected fill, measured in this bank's local coordinates.
            float required=16f;
            var fits=new List<int>();
            var rows=new List<LateBankCell>();
            float best=0;int most=0;string boundaryError=null;
            for(int r=startRatio;r<=ratio;r++){
            var candidates=targets[r];
            // Restrict the tie-ins by the surrounding fixed cap. Never lower a sample.
            var queue=new List<int2>(candidates.Keys);int cursor=0;
            while(cursor<queue.Count){
                var k=queue[cursor++];int cap=candidates[k];
                for(int a=-1;a<=1;a++)for(int b=-1;b<=1;b++){
                    var j=k+new int2(a,b);
                    if(!index.TryGetValue(j,out int ix)){cap=0;continue;}
                    int z=candidates.TryGetValue(j,out int desired)?desired:map.Levels[ix].Cap;
                    cap=math.min(cap,z+(int)math.floor(math.length(new float2(a,b)/h.Scale.xz)*h.Scale.y/2));
                }
                cap=math.max(cap,map.Levels[index[k]].Cap);
                if(cap>=candidates[k])continue;
                candidates[k]=cap;
                for(int a=-1;a<=1;a++)for(int b=-1;b<=1;b++){
                    var j=k+new int2(a,b);if(candidates.ContainsKey(j))queue.Add(j);
                }
            }
            var remaining=new HashSet<int2>(candidates.Keys.Where(p=>candidates[p]>map.Levels[index[p]].Cap));
            int rawCount=remaining.Count;most=math.max(most,rawCount);
            var patchCells=new List<int2>();
            float longest=0;
            foreach(var seed in candidates.Keys){
                if(!remaining.Remove(seed))continue;
                patchCells.Clear();patchCells.Add(seed);
                var bands=new Dictionary<int,float2>();
                for(int i=0;i<patchCells.Count;i++){
                    var pixel=patchCells[i];
                    var rel=Pos(pixel)-ring[e];
                    int band=(int)math.floor(math.dot(rel,along)/step);
                    float depth=math.dot(rel,outward);
                    bands[band]=bands.TryGetValue(band,out var range)
                        ?new float2(math.min(range.x,depth),math.max(range.y,depth)):new float2(depth);
                    for(int a=-1;a<=1;a++)for(int b=-1;b<=1;b++){
                        var next=pixel+new int2(a,b);
                        if(remaining.Remove(next))patchCells.Add(next);
                    }
                }
                int run=0,previous=-2,maxRun=0;
                foreach(var band in bands.Keys.OrderBy(x=>x)){
                    var range=bands[band];
                    if(range.y-range.x<step*1.5f)continue;
                    run=band==previous+1?run+1:1;
                    previous=band;maxRun=math.max(maxRun,run);
                }
                longest=math.max(longest,maxRun*step);
                if(maxRun<3||maxRun*step<required)continue;
                foreach(var p in patchCells){
                    var v=map.Levels[index[p]];
                    rows.Add(new LateBankCell{Revision=h.Revision,Edge=number,Ratio=r,Pixel=p,Original=v.Cap,Finished=(ushort)candidates[p]});
                }
            }
            if(rows.Any(v=>index[v.Pixel]>=existing||fenceMask.Contains(v.Pixel))){
                try{
                    if(!em.HasBuffer<LandfillJoinedPoint>(m_Surface.LateMainCover(site)))throw new InvalidOperationException("No joined cap perimeter.");
                    m_Surface.PrepareApron(site,h.Area,aprons[r]);
                }catch(Exception ex){
                    boundaryError=ex.Message;Mod.log.Info($"LATE_BOUNDARY edge={number} ratio={r} {ex.Message}");rows.Clear();
                }
            }else aprons[r]=null;
            best=math.max(best,longest);
            Mod.log.Info($"LATE_COVERAGE edge={number} ratio={r} raw={rawCount} longest={longest:F1} required={required:F1} accepted={rows.Count}");
            if(rows.Count>0)fits.Add(r);
            if(list)rows.Clear();
            }
            if(fits.Count==0&&boundaryError!=null)return $"Edge {number} has room for fill. {boundaryError}";
            if(fits.Count==0)return $"Edge {number} length {len:F1} m. Longest stretch deep enough for fill after terrain and perimeter checks is {best:F1} m. Minimum {required:F0} m. At most {most} cells can take fill.";
            if(list)return "OPTIONS|"+string.Join(",",fits)+"|"+priorRatio;
            rows.Sort((a,b)=>a.Pixel.x!=b.Pixel.x?a.Pixel.x.CompareTo(b.Pixel.x):a.Pixel.y.CompareTo(b.Pixel.y));
            Mod.log.Info($"LATE_BANK site={site} edge={number} ratio={ratio} apply={apply} cells={rows.Count} stale={stale}");

            double volume=rows.Sum(v=>(double)(v.Finished-v.Original))/(h.Scale.x*h.Scale.y*h.Scale.z);
            string info=$"Edge {number} outward 1:{ratio} - {rows.Count} cells - {volume:N1} cu m soil ({volume*1.15:N1} cu m loose).";
            if(aprons[ratio]!=null)info+=$" Fence moves up to {aprons[ratio].Depth:F1} m outward.";
            if(!apply){
                if(confirm&&(site!=lateSite||e!=lateEdge||ratio!=lateRatio||h.Revision!=lateRevision||lateSurvey!=m_OutwardSurveyFeatures||prior==null||!prior.SequenceEqual(rows)))return "Terrain changed. Check the edge again.";
                lateQuote=rows;lateSite=site;lateEdge=e;lateRatio=ratio;lateRevision=h.Revision;lateSurvey=m_OutwardSurveyFeatures;
                if(confirm)m_Surface.PendingApron=aprons[ratio];
                LatePlaced=(int)Math.Ceiling(volume);
                LateLoose=(int)Math.Ceiling(volume*1.15);
                LateGrassArea=(int)Math.Ceiling(aprons[ratio]?.Area??(rows.Count/(h.Scale.x*h.Scale.z)));
                LateTimes=LandfillPlayerOutwardConstruction.LateSchedule(m_Surface.GrassSeconds(site));
                return "READY|"+info+" Estimated work "+LateTimes.Sum()+" s at normal speed.";
            }
            if(site!=lateSite||e!=lateEdge||ratio!=lateRatio||h.Revision!=lateRevision||lateSurvey!=m_OutwardSurveyFeatures||
                prior==null||!prior.SequenceEqual(rows))return "The preview changed. Check the bank again.";
            var extension=aprons[ratio];
            var commit=m_Surface.PrepareApron(site,h.Area,extension);
            if(extension!=null){
                var planHeights=rows.ToDictionary(v=>v.Pixel,v=>v.Finished);
                foreach(float fraction in new[]{.25f,.5f,.75f}){
                    float x=math.lerp(extension.Start,extension.End,fraction);
                    var trace=new List<string>();
                    for(int d=-6;d<=10;d++){
                        var key=(int2)math.round((extension.Point(x,d*step)+h.Offset.xz)*h.Scale.xz);
                        if(!index.TryGetValue(key,out var idx)){trace.Add("missing");continue;}
                        var sample=map.Levels[idx];
                        var z=planHeights.TryGetValue(key,out var target)?target:sample.Cap;
                        trace.Add($"{z/h.Scale.y-h.Offset.y:F2}/{sample.Block}");
                    }
                    Mod.log.Info($"LATE_JOIN edge={number} x={x:F1} step={step:F2} heightsAndMasks={string.Join(",",trace)}");
                }
            }
            var edits=rows.Select(r=>new LandfillOutwardGradeCell{Pixel=r.Pixel,Units=r.Finished-r.Original}).ToArray();
            var raw=LandfillOutwardTerrainPatch.ReadCells(gridSystem,edits.Select(c=>c.Pixel));
            var patches=new List<LandfillOutwardTerrainPatch>();
            foreach(var group in LandfillOutwardTerrainPatch.Partition(edits)){
                for(int i=0;i<group.Length;i++)group[i].RawBefore=raw[group[i].Pixel];
                patches.Add(new LandfillOutwardTerrainPatch(gridSystem,grid,group));
            }
            if(!em.HasBuffer<LateBankCell>(site))em.AddBuffer<LateBankCell>(site);
            int lowStation=stations,highStation=0;
            foreach(var r in rows){
                int s=math.clamp((int)(math.dot(Pos(r.Pixel)-ring[e],along)*stations/len),0,stations-1);
                lowStation=math.min(lowStation,s);highStation=math.max(highStation,s+1);
            }
            var history=em.GetBuffer<LateBankCell>(site);int start=history.Length;
            history.EnsureCapacity(start+rows.Count);
            var levels=em.GetBuffer<ParkTerrainLevel>(site);
            var water=World.GetExistingSystemManaged<WaterSystem>();
            var savedGrades=em.GetBuffer<LandfillParkSample>(site);
            var revisions=em.GetBuffer<LandfillParkRevision>(site);
            int oldCount=savedGrades.Length,oldRevisions=revisions.Length;
            int packed=extension==null?int.Parse(codes[e*3+2]):2+6*(lowStation+512*highStation);
            int attempted=0;
            try{
                savedGrades.EnsureCapacity(oldCount+existing+rows.Count);
                for(int i=0;i<existing;i++)savedGrades.Add(map.Grades[i]);
                foreach(var patch in patches){
                    attempted++;
                    UnityEngine.Object.Destroy(patch.Write(gridSystem,water,true));
                    if(!LandfillOutwardTerrainPatch.ReadBase(gridSystem,patch.Min,patch.Size).SequenceEqual(patch.After))
                        throw new InvalidOperationException("Bank write failed verification.");
                }
                foreach(var r in rows){
                    int k=index[r.Pixel];
                    if(k>=existing){
                        var added=map.Grades[k];added.Operation=number;savedGrades.Add(added);
                        levels.Add(map.Levels[k]);k=levels.Length-1;
                    }
                    var level=levels[k];
                    level.Cap=level.Conversion=r.Finished;levels[k]=level;history.Add(r);
                }
                var updated=h;updated.Samples=new int2(oldCount,levels.Length);
                if(extension!=null)updated.FinishedArea+=extension.Area;
                revisions.Add(updated);
                em.AddComponentData(site,new LateParkPending{Revision=h.Revision,Edge=number,Ratio=ratio,Range=packed});
                commit?.Invoke();
                Mod.log.Info("LATE_BANK completed "+info);
                return "Completed. "+info;
            }catch{
                if(em.HasComponent<LateParkPending>(site))em.RemoveComponent<LateParkPending>(site);
                em.GetBuffer<LateBankCell>(site).ResizeUninitialized(start);
                levels=em.GetBuffer<ParkTerrainLevel>(site);
                levels.ResizeUninitialized(existing);em.GetBuffer<LandfillParkSample>(site).ResizeUninitialized(oldCount);
                em.GetBuffer<LandfillParkRevision>(site).ResizeUninitialized(oldRevisions);
                foreach(var r in rows)if(index[r.Pixel]<existing)levels[index[r.Pixel]]=map.Levels[index[r.Pixel]];
                while(attempted>0)UnityEngine.Object.Destroy(patches[--attempted].Write(gridSystem,water,false));
                throw;
            }
        }
    }
}
