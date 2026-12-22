using System;
using System.Collections.Generic;
using System.Linq;
using Game.Simulation;
using Unity.Collections;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    public sealed partial class LandfillPreparationSystem
    {
        private static readonly int2[] CrossSteps = {new int2(1,0), new int2(0,1), new int2(-1,0), new int2(0,-1)};

        // A tilted plane has zero residual. Check ridges and open gutters,
        // including cuts that the exterior bank check intentionally excludes.
        internal static string CheckHybridInterior(Dictionary<int2,int> cuts, Func<int2,float> level, string phase)
        {
            foreach(var group in cuts.GroupBy(k=>k.Value)){
                float high=0,low=0;
                int2 ridgePixel=default;
                int severe=0;
                foreach(var pair in group){
                    var p=pair.Key;
                    float residual=level(p)-.25f*CrossSteps.Sum(d=>level(p+d));
                    if(!math.isfinite(residual))return $"Edge {group.Key} terrain heights are unavailable.";
                    if(residual>high){high=residual;ridgePixel=p;}
                    low=math.max(low,-residual);
                    if(math.abs(residual)>1.25f)severe++;
                }
                Mod.log.Info($"HYBRID_INTERIOR phase={phase} edge={group.Key} samples={group.Count()} ridgeM={high:F3} hollowM={low:F3} severe={severe} ridgePixel={ridgePixel}");
                if(severe>0 && phase!="before")
                    return $"Edge {group.Key} has a sharp interior change ({math.max(high,low):F1} m above or below nearby ground). Review the Hybrid subsection before Capping.";
            }
            return "";
        }

        private string SmoothHybridInterior(ref LandfillOutwardGradeCell[] plan, float2[] ring,
            List<LandfillCornerFinish> faces, TerrainHeightData grid, List<LandfillGradingTopsoil> quotes,
            FixedList4096Bytes<LandfillGradingMound> mounds, LandfillPreparationDraft draft)
        {
            var hybrid=new HashSet<int>(faces.Where(f=>!f.Dirt).Select(f=>f.Node+1));
            var cuts=plan.Where(c=>c.Units<0 && hybrid.Contains(c.Operation)).ToDictionary(c=>c.Pixel,c=>c.Operation);
            if(cuts.Count==0)return "";
            var map=plan.ToDictionary(c=>c.Pixel);
            var fixedPoints=new HashSet<int2>();
            foreach(var node in ring){
                var a=(int2)math.floor((node+grid.offset.xz)*grid.scale.xz);
                for(int i=0;i<2;i++)for(int j=0;j<2;j++)fixedPoints.Add(a+new int2(i,j));
            }
            var source=new Dictionary<int2,float>();
            var delta=new Dictionary<int2,int>();
            float2 Point(int2 k)=>(float2)k/grid.scale.xz-grid.offset.xz;
            float Base(int2 k){
                if(source.TryGetValue(k,out var h))return h;
                float2 p=Point(k);
                return source[k]=map.TryGetValue(k,out var c)?c.Height:TerrainUtils.SampleHeight(ref grid,new float3(p.x,0,p.y));
            }
            float Level(int2 k)=>Base(k)+(delta.TryGetValue(k,out var u)?u:map.TryGetValue(k,out var c)?c.Units:0)/grid.scale.y;
            CheckHybridInterior(cuts,Level,"before");
            var owners=new Dictionary<int2,int>();
            var wet=World.GetExistingSystemManaged<WaterSystem>().GetSurfaceData(out var ready);
            ready.Complete();
            if(!wet.isCreated||!wet.hasDepths)return "Water data is unavailable for Hybrid smoothing.";
            var seen=new HashSet<int2>();
            float guard=math.length(1f/grid.scale.xz);
            bool Protected(float2 p){
                foreach(var m in mounds)if(math.distance(p,m.Center)<=m.Radius)return true;
                foreach(var face in faces)
                for(int i=1;i<face.Fence.Length;i++){
                    var a=face.Fence[i-1];var d=face.Fence[i]-a;
                    if(math.distance(p,a+d*math.saturate(math.dot(p-a,d)/math.max(.001f,math.lengthsq(d))))<=guard)return true;
                }
                return false;
            }
            // Bound each bank by its actual planned cut. Do not let either
            // smoothing pass spill over the inner crest into existing hills.
            var bands=cuts.GroupBy(c=>c.Value).ToDictionary(g=>g.Key,g=>{
                var origin=ring[g.Key-1];
                var along=math.normalizesafe(ring[g.Key%ring.Length]-origin);
                var across=new float2(-along.y,along.x);
                var points=g.Select(c=>Point(c.Key)-origin).ToArray();
                // Allow the strip to reach a constructed mixed join longitudinally.
                // Never move the inner limit, or extend across an unbuilt end.
                int end=g.Key%ring.Length;
                bool Joined(int n,int adjacent)=>faces.Any(f=>f.Dirt && f.Node==adjacent)
                    && map.Values.Any(c=>c.Operation==-(n+1));
                float low=points.Min(p=>math.dot(p,along)),high=points.Max(p=>math.dot(p,along));
                float extension=4*math.min(1/grid.scale.x,1/grid.scale.z);
                if(Joined(g.Key-1,(g.Key-2+ring.Length)%ring.Length))low=math.min(low,-extension);
                if(Joined(end,end))high=math.max(high,math.distance(origin,ring[end])+extension);
                return (origin,along,across,depth:points.Max(p=>math.abs(math.dot(p,across))),low,high);
            });
            // Keep mounds, access points and rail supports fixed.
            foreach(var cut in cuts)
            for(int y=-4;y<=4;y++)for(int x=-4;x<=4;x++){
                var k=cut.Key+new int2(x,y);
                if(x*x+y*y>16||seen.Contains(k)||fixedPoints.Contains(k)||math.any(k<1)||math.any(k>=grid.resolution.xz-1))continue;
                var p=Point(k);
                var band=bands[cut.Value];
                float station=math.dot(p-band.origin,band.along);
                // Beyond the straight end only allow the shared corner strip.
                if((station<0||station>math.distance(band.origin,ring[cut.Value%ring.Length])) &&
                    !CrossSteps.Any(d=>Enumerable.Range(1,4).Any(r=>map.TryGetValue(k+d*r,out var near)&&
                       near.Operation==-(station<0?cut.Value:cut.Value%ring.Length+1))))continue;
                if(math.abs(math.dot(p-band.origin,band.across))>band.depth+.001f ||
                    station<band.low-.001f || station>band.high+.001f)continue;
                seen.Add(k);
                if(!LandfillOutwardCornerGrade.InsideRing(ring,p)||Protected(p))continue;
                if(map.TryGetValue(k,out var c)){
                    if(!cuts.ContainsKey(k) && (c.Units<=0||hybrid.Contains(c.Operation)||!quotes.Any(q=>q.Location==c.Operation)))continue;
                    owners[k]=c.Operation;
                    delta[k]=c.Units;
                }else{
                    if(OutwardSurveyConflict(m_OutwardSurveyFeatures,p,guard*.5f)!=null||
                        WaterUtils.SampleDepth(ref wet,new float3(p.x,0,p.y))>=.05f)continue;
                    owners[k]=cut.Value;
                    delta[k]=0;
                }
            }
            var groups=cuts.Keys.Where(delta.ContainsKey).GroupBy(k=>cuts[k]).Select(g=>g.ToArray()).ToArray();
            var next=new Dictionary<int2,double>();
            for(int pass=0;pass<20;pass++){
                foreach(var kv in delta){
                    var k=kv.Key;
                    double move=(.25*CrossSteps.Sum(d=>Level(k+d))-Level(k))*.72*grid.scale.y;
                    if(cuts.ContainsKey(k))next[k]=kv.Value+move;
                    else next[k]=Math.Max(map.ContainsKey(k)?1:0,Math.Min(2047,kv.Value+move));
                }
                // Project each edge onto its original integer cut volume, even
                // when some points hit the no-fill boundary of the cut.
                foreach(var keys in groups){
                    long total=keys.Sum(k=>(long)map[k].Units);
                    double lo=-8192,hi=8192;
                    double Clamp(int2 k,double shift)=>Math.Max(-Math.Min(2047,(int)map[k].RawBefore),Math.Min(-1,next[k]+shift));
                    for(int j=0;j<30;j++){
                        double mid=(lo+hi)*.5;
                        if(keys.Sum(k=>Clamp(k,mid))<total)lo=mid;else hi=mid;
                    }
                    foreach(var k in keys)next[k]=Clamp(k,lo);
                    long need=total-keys.Sum(k=>(long)Math.Floor(next[k]));
                    foreach(var k in keys.OrderByDescending(k=>next[k]-Math.Floor(next[k])))
                        next[k]=Math.Floor(next[k])+(need-->0?1:0);
                }
                foreach(var kv in next)delta[kv.Key]=(int)Math.Round(kv.Value);
            }
            foreach(var keys in groups)if(keys.Sum(k=>(long)delta[k]-map[k].Units)!=0||keys.Any(k=>delta[k]>=0))
                return "The Hybrid transition could not preserve the approved waste move.";
            // A fitted corner can bridge a long setback. Use its actual terrain
            // pixels, not the distance between the two straight subsections.
            // Reuse displaced material inside the same bank before importing soil.
            var claimed=new HashSet<int2>();
            var localMove=new Dictionary<int2,int>();
            double unitVolume=1.0/((double)grid.scale.x*grid.scale.y*grid.scale.z);
            foreach(var face in faces.Where(f=>!f.Dirt)){
                int edge=face.Node;
                if(!bands.TryGetValue(edge+1,out var strip))continue;
                foreach(int node in new[]{edge,(edge+1)%ring.Length}){
                    int other=node==edge?(edge+ring.Length-1)%ring.Length:node;
                    if(!faces.Any(f=>f.Dirt && f.Node==other))continue;
                    var join=plan.Where(c=>c.Operation==-(node+1)).Select(c=>c.Pixel).ToArray();
                    if(join.Length==0)continue;
                    var reach=new HashSet<int2>();
                    foreach(var p in join){
                        if(math.distance(Point(p),ring[node])>80f)continue;
                        for(int z=-6;z<=6;z++)for(int x=-6;x<=6;x++)
                            if(x*x+z*z<=36)reach.Add(p+new int2(x,z));
                    }
                    var work=delta.Keys.Where(k=>owners[k]==edge+1 && reach.Contains(k) &&
                        !claimed.Contains(k) && (!map.ContainsKey(k)||cuts.ContainsKey(k)))
                        .OrderBy(k=>k.y).ThenBy(k=>k.x).ToArray();
                    if(work.Length<3)continue;
                    var initial=work.ToDictionary(k=>k,k=>delta[k]);
                    // Interpolate the *finished* cross sections. Sample a full
                    // Hybrid row back from its taper and the connected outward
                    // bank at the corresponding depth, never the interior hills.
                    float2 axis=node==edge?strip.along:-strip.along;
                    float Station(int2 p)=>math.dot(Point(p)-ring[node],axis);
                    float Depth(int2 p)=>math.abs(math.dot(Point(p)-ring[node],strip.across));
                    float step=math.max(1f/grid.scale.x,1f/grid.scale.z);
                    var hybridRow=map.Keys.Where(k=>map[k].Operation==edge+1 && map[k].Units<0).ToArray();
                    float row=hybridRow.Min(Station)+math.min(5*step,.45f*(hybridRow.Max(Station)-hybridRow.Min(Station)));
                    double grade=1.0/Math.Max(2,Math.Min(DraftRatio(draft.Choices[edge*3+1]),DraftRatio(draft.Choices[other*3+1])));
                    var bank=join.Concat(map.Keys.Where(k=>map[k].Operation==other+1 && map[k].Units>0))
                        .Where(k=>math.distance(Point(k),ring[node])<65f).ToArray();
                    var target=new Dictionary<int2,double>();
                    foreach(var k in work){
                        float s=Station(k),depth=Depth(k);
                        if(s>=row)continue;
                        var left=hybridRow.Where(p=>Station(p)>=row-step && math.abs(Depth(p)-depth)<2*step)
                            .OrderBy(p=>math.abs(Station(p)-row)+2*math.abs(Depth(p)-depth)).Take(3).ToArray();
                        var right=bank.Where(p=>Station(p)<s && math.distance(Point(k),Point(p))<=10*step)
                            .OrderBy(p=>math.distancesq(Point(k),Point(p))+2*math.pow(Depth(p)-depth,2f)).Take(3).ToArray();
                        if(left.Length==0||right.Length==0)continue;
                        float a=left.Average(Station),b=right.Average(Station);
                        if(a<=s||a-b<step)continue;
                        float t=math.saturate((s-b)/(a-b));
                        target[k]=math.lerp(right.Average(Level),left.Average(Level),t);
                    }
                    var rawLevels=LandfillOutwardTerrainPatch.ReadCells(World.GetExistingSystemManaged<TerrainSystem>(),work);
                    // Limit both short and long chords of the actual heightmap.
                    // Only evaluate chords in the working strip or to a built
                    // bank. Never pull an interior hill into the smoothing pass.
                    var editable=new HashSet<int2>(work);
                    var stencil=new Dictionary<int2,List<(int2 pixel,double rise)>>();
                    foreach(var k in work){
                        var list=stencil[k]=new List<(int2,double)>();
                        for(int dz=-1;dz<=1;dz++)for(int dx=-1;dx<=1;dx++){
                            if(dx==0&&dz==0)continue;
                            for(int r=1;r<=5;r++){
                                var p=k+new int2(dx,dz)*r;
                                if(!editable.Contains(p)&&!bank.Contains(p)&&!hybridRow.Contains(p))break;
                                list.Add((p,math.distance(Point(p),Point(k))*grade));
                                if(!editable.Contains(p))break;
                            }
                        }
                    }
                    double Excess(int2 k){
                        double low=double.NegativeInfinity,high=double.PositiveInfinity;
                        foreach(var d in stencil[k]){
                            double h=Level(d.pixel);
                            low=Math.Max(low,h-d.rise);high=Math.Min(high,h+d.rise);
                        }
                        double current=Level(k);
                        return (low>high?(low+high)*.5:Math.Max(low,Math.Min(high,current)))-current;
                    }
                    double Peak()=>work.Max(k=>Math.Abs(Excess(k)));
                    double peakBefore=Peak();
                    double Residual(int2 k){
                        double diff=0;
                        foreach(var d in CrossSteps){
                            diff+=.65*(Level(k+d)-Level(k));
                            diff+=.35*(Level(k+d*3)-Level(k));
                        }
                        double local=diff*.25;
                        double profile=target.TryGetValue(k,out var h)?h-Level(k):local;
                        return .40*local+.38*Excess(k)+.22*profile;
                    }
                    double Score()=>Math.Sqrt(work.Average(k=>{double r=Residual(k);return r*r;}));
                    double beforeScore=Score();
                    long original=work.Sum(k=>(long)delta[k]);
                    int bill=quotes.FindIndex(q=>q.Location==-(node+1));
                    // Reuse surplus cut in the planned shared fill before
                    // importing soil. Do not enlarge or re-cut any mound.
                    long credit=bill<0?0:Math.Max(0L,(long)Math.Floor(quotes[bill].Volume/unitVolume)-1);
                    credit=Math.Min(credit,join.Sum(k=>Math.Max(0L,map[k].Units)));
                    long saved=0;
                    var best=new Dictionary<int2,int>(initial);
                    double bestScore=beforeScore;
                    // Lowering the join can expose a step one pixel beyond its
                    // boundary. Check the fixed rim too, without editing it.
                    var rim=work.SelectMany(k=>CrossSteps.Select(d=>k+d))
                        .Where(k=>cuts.ContainsKey(k)&&!editable.Contains(k)).Distinct().ToArray();
                    bool Safe(int2 k)=>Math.Abs(Level(k)-.25*CrossSteps.Sum(d=>Level(k+d)))<=1.08;
                    for(int pass=0;pass<32;pass++){
                        foreach(var k in work)next[k]=delta[k]+.55*grid.scale.y*Residual(k);
                        double Bound(int2 k,double shift){
                            double travel=grid.scale.y*5.0;
                            double low=Math.Max(initial[k]-travel,Math.Max(-2047,-(int)rawLevels[k]));
                            double high=Math.Min(initial[k]+travel,cuts.ContainsKey(k)?-1:Math.Min(2047,65535-(int)rawLevels[k]));
                            return Math.Max(low,Math.Min(high,next[k]+shift));
                        }
                        long total=Math.Max(original-credit,Math.Min(original,(long)Math.Round(work.Sum(k=>Bound(k,0)))));
                        double lo=-8192,hi=8192;
                        for(int j=0;j<32;j++){
                            double mid=(lo+hi)*.5;
                            if(work.Sum(k=>Bound(k,mid))<total)lo=mid;else hi=mid;
                        }
                        foreach(var k in work)delta[k]=(int)Math.Floor(Bound(k,lo));
                        long left=total-work.Sum(k=>(long)delta[k]);
                        foreach(var k in work.OrderByDescending(k=>Bound(k,lo)-delta[k])){
                            if(left==0)break;
                            if(delta[k]+1<=Math.Ceiling(Bound(k,lo))){delta[k]++;left--;}
                        }
                        if(left!=0)return "The shared Hybrid corner could not balance its waste move.";
                        // Keep only balanced iterations that do not introduce a sharp step.
                        double score=Score();
                        if(score<bestScore && Peak()<=peakBefore+.001 && rim.All(Safe) &&
                            work.Where(k=>delta[k]<0).All(Safe)){
                            bestScore=score;
                            saved=original-total;
                            foreach(var k in work)best[k]=delta[k];
                        }
                    }
                    // Retain the largest safe fraction if the first step was too large.
                    if(bestScore==beforeScore){
                        var full=work.ToDictionary(k=>k,k=>delta[k]);
                        for(int n=31;n>0;n--){
                            foreach(var k in work)delta[k]=initial[k]+(int)Math.Round((full[k]-initial[k])*n/32.0);
                            long surplus=original-work.Sum(k=>(long)delta[k]);
                            if(surplus<0||surplus>credit||!rim.All(Safe)||!work.Where(k=>delta[k]<0).All(Safe)||
                                Peak()>peakBefore+.001||Score()>=beforeScore)continue;
                            saved=surplus;
                            foreach(var k in work)best[k]=delta[k];
                            break;
                        }
                    }
                    foreach(var k in work)delta[k]=best[k];
                    // Compare the pre-work heightmap with the fitted join. Keep
                    // original relief where it survives with the same sign.
                    // Relax individual cells so one fixed rim pixel cannot
                    // prevent the opposite side of the join from settling.
                    double Bend(int2 k,int r,bool before){
                        double H(int2 p)=>before?Base(p):Level(p);
                        return H(k)-.25*CrossSteps.Sum(d=>H(k+d*r));
                    }
                    var originalBend=work.ToDictionary(k=>k,k=>(near:Bend(k,1,true),wide:Bend(k,2,true)));
                    double Added(double now,double old)=>now-Math.Max(Math.Min(now,0),Math.Min(Math.Max(now,0),old));
                    double Artifact(int2 k){
                        var prior=originalBend[k];
                        return .65*Added(Bend(k,1,false),prior.near)+.35*Added(Bend(k,2,false),prior.wide);
                    }
                    double Rough()=>Math.Sqrt(work.Average(k=>Math.Pow(Artifact(k),2)));
                    double roughStart=Rough(),roughBest=roughStart,profileBest=Score(),limitPeak=Peak();
                    // Transfer equal raw height units between added ridges and
                    // hollows. Never spend more soil or edit an interior mound.
                    var affected=work.ToDictionary(k=>k,k=>new HashSet<int2>{k});
                    foreach(var k in work){
                        foreach(var d in stencil[k])
                            if(editable.Contains(d.pixel))affected[d.pixel].Add(k);
                        foreach(var d in CrossSteps)for(int r=1;r<=3;r++){
                            var p=k+d*r;
                            if(editable.Contains(p))affected[p].Add(k);
                        }
                    }
                    double profileStart=profileBest;
                    // Allow at most 2 cm RMS deviation from the first fit,
                    // always better than the uncorrected profile.
                    double ceiling=Math.Min(beforeScore-1e-7,profileStart+.02);
                    int accepted=0,unsafeCount=0,peakCount=0,profileCount=0,roughCount=0,boundsCount=0;
                    double Square(double v)=>v*v;
                    double Energy(int2 k)=>Square(Artifact(k));
                    double Fit(int2 k)=>Square(Residual(k));
                    double fitTotal=Square(profileStart)*work.Length;
                    bool Allowed(int2 k,int value)=>Math.Abs(value-initial[k])<=5*grid.scale.y &&
                        value>=Math.Max(-2047,-(int)rawLevels[k]) &&
                        value<=Math.Min(cuts.ContainsKey(k)?-1:2047,65535-(int)rawLevels[k]);
                    bool SafeAround(int2 k)=>Safe(k)&&CrossSteps.All(d=>
                        !cuts.ContainsKey(k+d)&&!editable.Contains(k+d)||Safe(k+d));
                    for(int pass=0;pass<6;pass++){
                        int previous=accepted;
                        var lows=work.Where(p=>Artifact(p)<-.025).OrderBy(Artifact).ToArray();
                        if(lows.Length==0)break;
                        foreach(var high in work.Where(p=>Artifact(p)>.025).OrderByDescending(Artifact).Take(24).ToArray()){
                            foreach(var low in lows.Where(p=>Artifact(p)<-.025).Take(5)){
                                int units=(int)Math.Round(.45*grid.scale.y*Math.Min(Artifact(high),-Artifact(low)));
                                if(units<=0)break;
                                var area=affected[high].Union(affected[low]).ToArray();
                                double energy=area.Sum(Energy),fit=area.Sum(Fit);
                                int h=delta[high],l=delta[low];
                                bool took=false;
                                for(;units>0;units/=2){
                                    if(!Allowed(high,h-units)||!Allowed(low,l+units)){boundsCount++;continue;}
                                    delta[high]=h-units;delta[low]=l+units;
                                    if(!SafeAround(high)||!SafeAround(low))unsafeCount++;
                                    else if(area.Sum(Energy)>=energy-1e-8)roughCount++;
                                    else if(area.Any(p=>Math.Abs(Excess(p))>limitPeak+.001))peakCount++;
                                    else{
                                        double trial=fitTotal+area.Sum(Fit)-fit;
                                        if(trial<=Square(ceiling)*work.Length && ceiling>0){
                                            fitTotal=trial;took=true;accepted++;break;
                                        }
                                        profileCount++;
                                    }
                                    delta[high]=h;delta[low]=l;
                                }
                                if(took)break;
                            }
                        }
                        if(accepted==previous)break;
                    }
                    // One small finishing cut on the strongest newly introduced lip.
                    // Match the live four-neighbour check and protect pre-existing relief.
                    double AddedLip(int2 p)=>Added(Bend(p,1,false),originalBend[p].near);
                    var lip=work.OrderByDescending(AddedLip).First();
                    double lipStart=AddedLip(lip);
                    int trim=0;
                    double trimLimit=Math.Min(beforeScore-1e-7,profileStart+.03);
                    if(lipStart>.10 && Artifact(lip)>0 && trimLimit>0){
                        double rough=Rough();
                        var vicinity=work.SelectMany(k=>CrossSteps.Select(d=>k+d)).Concat(work).Distinct().ToArray();
                        double highMark=vicinity.Max(k=>Bend(k,1,false));
                        double lowMark=vicinity.Min(k=>Bend(k,1,false));
                        int cap=(int)Math.Floor(grid.scale.y*Math.Min(.125,lipStart*.5));
                        foreach(var basin in work.Where(p=>AddedLip(p)<-.025 && Artifact(p)<0)
                            .OrderBy(AddedLip).Take(8).ToArray()){
                            int h=delta[lip],l=delta[basin];
                            int units=Math.Min(cap,(int)Math.Floor(-AddedLip(basin)*grid.scale.y*.75));
                            for(;units>0;units/=2){
                                if(!Allowed(lip,h-units)||!Allowed(basin,l+units))continue;
                                delta[lip]=h-units;delta[basin]=l+units;
                                if(SafeAround(lip)&&SafeAround(basin)&&Rough()<rough &&
                                    work.Max(AddedLip)<lipStart && Score()<=trimLimit &&
                                    Peak()<=limitPeak+.001 && vicinity.All(k=>Bend(k,1,false)<=highMark+.0001 &&
                                    Bend(k,1,false)>=lowMark-.0001)){
                                    trim=units;accepted++;ceiling=trimLimit;break;
                                }
                                delta[lip]=h;delta[basin]=l;
                            }
                            if(trim>0)break;
                        }
                    }
                    roughBest=Rough();profileBest=Score();
                    bool rollback=accepted>0 && (roughBest>=roughStart || profileBest>ceiling+1e-6 ||
                        Peak()>limitPeak+.001 || !rim.All(Safe) || !work.Where(k=>delta[k]<0).All(Safe) ||
                        original-work.Sum(k=>(long)delta[k])!=saved);
                    if(rollback){
                        foreach(var k in work)delta[k]=best[k];
                        roughBest=roughStart;profileBest=profileStart;
                    }
                    Mod.log.Info($"JOIN_RELIEF node={node+1} pixels={work.Count(k=>delta[k]!=best[k])} addedBendRmsM={roughStart:F3}->{roughBest:F3} profileRmsM={profileStart:F3}->{profileBest:F3} pairs={accepted} rollback={rollback} bounds={boundsCount} rim={unsafeCount} peak={peakCount} profile={profileCount} rough={roughCount}");
                    Mod.log.Info($"JOIN_LIP node={node+1} pixel={lip} originalBendM={originalBend[lip].near:F3} addedM={lipStart:F3}->{AddedLip(lip):F3} trimM={(rollback?0:trim)/grid.scale.y:F3} rollback={rollback}");
                    // Fair the entire eligible overlap, including broad ridges which
                    // are nearly planar at one-cell spacing. Both end profiles are
                    // fixed targets. Only move grading-added relief within the band.
                    var widePrior=work.ToDictionary(k=>k,k=>Bend(k,3,true));
                    double Broad(int2 k)=>.45*Artifact(k)+.55*Added(Bend(k,3,false),widePrior[k]);
                    double SpanEnergy(int2 k)=>Square(Broad(k))+.5*Energy(k);
                    double SpanRms()=>Math.Sqrt(work.Average(SpanEnergy));
                    double startSpan=SpanRms(),startRough=Rough(),startFit=Score(),startPeak=Peak();
                    var previousBand=work.ToDictionary(k=>k,k=>delta[k]);
                    var border=work.SelectMany(k=>CrossSteps.Select(d=>k+d)).Concat(work).Distinct().ToArray();
                    double highLimit=border.Max(k=>Bend(k,1,false)),lowLimit=border.Min(k=>Bend(k,1,false));
                    long reuse=0;
                    int maxStep=(int)Math.Floor(.45*grid.scale.y);
                    double fitBudget=Math.Min(beforeScore-1e-7,startFit+.065);
                    for(int sweep=0;sweep<5;sweep++){
                        int moves=0;
                        foreach(var k in work.Where(target.ContainsKey).OrderByDescending(p=>Math.Abs(Broad(p))).ToArray()){
                            double bend=Broad(k),toward=target[k]-Level(k);
                            if(Math.Abs(bend)<.024 || toward*bend>=0)continue;
                            int direction=bend>0?-1:1;
                            // Net cuts substitute waste for imported material in the
                            // same join. Local hollows may consume only that surplus.
                            long budget=direction<0?credit-saved-reuse:reuse;
                            if(budget<=0)continue;
                            int old=delta[k];
                            int amount=(int)Math.Min(budget,Math.Round(grid.scale.y*Math.Min(Math.Abs(toward),.60*Math.Abs(bend))));
                            var near=affected[k];
                            double cost=near.Sum(SpanEnergy);
                            for(;amount>0;amount/=2){
                                int value=old+direction*amount;
                                if(!Allowed(k,value)||Math.Abs(value-previousBand[k])>maxStep)continue;
                                delta[k]=value;
                                if(SafeAround(k)&&near.Sum(SpanEnergy)<cost-1e-8 &&
                                    near.All(p=>Math.Abs(Excess(p))<=startPeak+.001) &&
                                    Score()<=fitBudget && CrossSteps.Select(d=>k+d).Append(k).All(p=>
                                        Bend(p,1,false)<=highLimit+.001 && Bend(p,1,false)>=lowLimit-.001)){
                                    reuse-=direction*amount;moves++;break;
                                }
                                delta[k]=old;
                            }
                        }
                        if(moves==0)break;
                    }
                    if(SpanRms()>=startSpan || Rough()>startRough+.003 || Score()>fitBudget ||
                        Peak()>startPeak+.001 || !rim.All(Safe) || !work.Where(k=>delta[k]<0).All(Safe) ||
                        saved+reuse>credit || reuse<0 || original-work.Sum(k=>(long)delta[k])!=saved+reuse){
                        foreach(var k in work)delta[k]=previousBand[k];
                        reuse=0;
                    }
                    saved+=reuse;
                    Mod.log.Info($"JOIN_BAND node={node+1} eligible={work.Length} paired={target.Count} changed={work.Count(k=>delta[k]!=previousBand[k])} broadM={startSpan:F4}->{SpanRms():F4} roughM={startRough:F4}->{Rough():F4} extraShoulderM3={reuse*unitVolume:F2} protectedEdits={work.Count(k=>delta[k]!=previousBand[k] && (Protected(Point(k))||fixedPoints.Contains(k)))}");
                    double afterScore=Score();
                    if(afterScore>=beforeScore){foreach(var k in work)delta[k]=initial[k];continue;}
                    long cut=0,fill=0,extra=0;
                    foreach(var k in work){
                        claimed.Add(k);
                        int diff=delta[k]-initial[k];
                        localMove[k]=diff;
                        cut+=Math.Max(0,-diff);fill+=Math.Max(0,diff);
                        extra+=Math.Min(0,initial[k])-Math.Min(0,delta[k]);
                        if(delta[k]<0)cuts[k]=edge+1;
                    }
                    if(cut!=fill+saved)return "The shared corner has unmatched material.";
                    if(saved>0){
                        var q=quotes[bill];q.Volume-=saved*unitVolume;quotes[bill]=q;
                    }
                    Mod.log.Info($"JOIN_HEIGHTMAP node={node+1} maxGradeTarget={grade:P1} envelopeErrorM={peakBefore:F3}->{Peak():F3} shoulderReuseM3={saved*unitVolume:F2}");
                    Mod.log.Info($"JOIN_PROFILES node={node+1} hybrid={edge+1} outward={other+1} paired={target.Count} rowM={row:F2}");
                    Mod.log.Info($"JOIN_INTERIOR node={node+1} edge={edge+1} samples={work.Length} cutM3={cut*unitVolume:F2} localFillM3={fill*unitVolume:F2} netExtraWasteCutM3={extra*unitVolume:F2} rmsM={beforeScore:F3}->{afterScore:F3}");
                }
            }
            string issue=CheckHybridInterior(cuts,Level,"design");
            if(issue.Length!=0)return issue;
            var added=delta.Keys.Where(k=>!map.ContainsKey(k)&&delta[k]!=0).ToArray();
            var system=World.GetExistingSystemManaged<TerrainSystem>();
            var raw=added.Length==0?null:LandfillOutwardTerrainPatch.ReadCells(system,added);
            var changed=new List<LandfillOutwardGradeCell>();
            var soil=new Dictionary<int,long>();
            foreach(var kv in delta){
                var k=kv.Key;
                localMove.TryGetValue(k,out int moved);
                if(!cuts.ContainsKey(k) || moved!=0 && !map.ContainsKey(k)){
                    soil.TryGetValue(owners[k],out long units);
                    soil[owners[k]]=units+kv.Value-moved-(map.TryGetValue(k,out var prior)?prior.Units:0);
                }
                if(kv.Value==0)continue;
                if(!map.TryGetValue(k,out var c))c=new LandfillOutwardGradeCell {Pixel=k,Height=Base(k),RawBefore=raw[k],Operation=owners[k]};
                if(kv.Value==c.Units)continue;
                c.Units=kv.Value;
                map[k]=c;
                changed.Add(c);
            }
            if(changed.Count==0)return "";
            issue=ReviewOutwardGround(changed.ToArray(),default,ref grid,m_OutwardSurveyFeatures,out _,changed.Sum(c=>(long)c.Units),true);
            if(issue.Length!=0)return issue;
            double density=(double)grid.scale.x*grid.scale.y*grid.scale.z;
            foreach(var pair in soil){
                int i=quotes.FindIndex(q=>q.Location==pair.Key);
                var q=i<0?new LandfillGradingTopsoil {Location=pair.Key}:quotes[i];
                q.Volume+=pair.Value/density;
                if(q.Volume<0)return "The Hybrid transition exceeds the remaining soil allowance.";
                if(i<0)quotes.Add(q);else quotes[i]=q;
            }
            plan=map.Values.OrderBy(c=>c.Pixel.y).ThenBy(c=>c.Pixel.x).ToArray();
            Mod.log.Info($"HYBRID_SMOOTH adjusted={changed.Count} new={added.Length} joinCreditM3={-localMove.Values.Sum(v=>(long)v)/density:F2} soilM3={soil.Values.Sum()/density:F2}");
            return "";
        }
    }
}
