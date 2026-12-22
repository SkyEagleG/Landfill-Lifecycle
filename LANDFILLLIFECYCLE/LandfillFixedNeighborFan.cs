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
        // A single dirt shoulder meeting a fixed face. Extend the toe
        // around the node on an arc to the external ray of the angle bisector.
        // All edits stay local until the complete footprint passes review.
        private static bool FixedGradeNeighbor(LandfillPreparationDraft draft, int edge, bool atEnd)
        {
            int count = draft.Choices.Length / 3;
            if (count < 3 || edge < 0 || edge >= count || draft.Choices.Length != 3 * count) return false;
            int kind = draft.Choices[((edge + (atEnd ? 1 : count - 1)) % count) * 3];
            return kind == 0 || kind == 1; // As-is or reserved wall.
        }

        // A shared join can refill an earlier footing on a short bank. Use the
        // final return segments, including their anchor on the old perimeter.
        private static void EaseFixedReturns(LandfillOutwardGradeCell[] cells,
            List<LandfillCornerFinish> faces, LandfillPreparationDraft draft,
            float3 scale, float3 offset, List<LandfillGradingTopsoil> quotes)
        {
            double density=(double)scale.x*scale.y*scale.z;
            var removed=new Dictionary<int,long>();
            foreach(var face in faces)
            for(int end=0;end<2;end++)
            {
                if(!FixedGradeNeighbor(draft,face.Node,end==1) || face.Fence.Length<3) continue;
                int i=end==0?0:face.Fence.Length-1;
                float2 a=face.Fence[i], v=face.Fence[i==0?1:i-1]-a;
                float len=math.length(v);
                if(len<2f) continue;
                float2 dir=v/len;
                float support=math.csum(math.abs(new float2(-dir.y,dir.x))/scale.xz);
                float width=math.clamp(.22f*len,2f*support,30f);
                int changed=0;
                float before=0,after=0;
                for(int k=0;k<cells.Length;k++)
                {
                    var c=cells[k];
                    if(c.Units<=1 || (c.Operation!=face.Node+1 && c.Operation>=0)) continue;
                    float2 p=(float2)c.Pixel/scale.xz-offset.xz-a;
                    float d=math.length(p-dir*math.clamp(math.dot(p,dir),0f,len));
                    if(d>=support+width) continue;
                    // Never lower native ground. One quantization unit keeps the
                    // validated undo footprint and its operation IDs intact.
                    int keep=math.max(1,(int)math.round(c.Units*math.smoothstep(support,support+width,d)));
                    if(d<=support) { before=math.max(before,c.Units/scale.y); after=math.max(after,keep/scale.y); }
                    if(keep>=c.Units) continue;
                    removed.TryGetValue(c.Operation,out long prev);
                    removed[c.Operation]=prev+c.Units-keep;
                    cells[k].Units=keep;
                    changed++;
                }
                Mod.log.Info($"FINAL_RETURN edge={face.Node+1} end={end} anchor={a} length={len:F2} easing={width:F2} samples={changed} maxAddedAtRailM={before:F3}->{after:F3}");
            }
            foreach(var entry in removed)
            {
                int index=quotes.FindIndex(q=>q.Location==entry.Key);
                if(index<0) continue;
                var q=quotes[index];
                q.Volume-=entry.Value/density;
                quotes[index]=q;
            }
        }

        private void FitFixedNeighborFan(Entity area, ShoulderReview stage, LandfillPreparationDraft draft, int index, bool atEnd)
        {
            float setback=stage.RetryReturn;
            stage.RetryReturn=0;
            bool clipped=setback>0;
            var ring=stage.Outline;
            var old=stage.Surfaces[index];
            int edge=old.Node, next=(edge+1)%ring.Length;
            int neighbor=atEnd?next:(edge+ring.Length-1)%ring.Length;
            if (!old.Dirt || !FixedGradeNeighbor(draft,edge,atEnd) || old.Fence.Length<4 ||
                (atEnd ? stage.Ends : stage.Starts).Contains(index)) return;
            // Work in local coordinates with the selected end first. Restore
            // winding before passing the physical perimeter to the game.
            void Reverse(ref LandfillCornerFinish piece)
            {
                for(int i=0,j=piece.Fence.Length-1;i<j;i++,j--)
                {
                    var tmp=piece.Fence[i];piece.Fence[i]=piece.Fence[j];piece.Fence[j]=tmp;
                }
                for(int i=0,j=piece.Surface.Length-1;i<j;i++,j--)
                {
                    var tmp=piece.Surface[i];piece.Surface[i]=piece.Surface[j];piece.Surface[j]=tmp;
                }
            }
            if(atEnd) Reverse(ref old);
            float2 node=ring[atEnd?next:edge], axis=math.normalize(ring[atEnd?edge:next]-node);
            float2 other=math.normalize(ring[atEnd?(next+1)%ring.Length:neighbor]-node);
            string label=$"edge={edge+1} neighbor={neighbor+1} end={atEnd}";
            float2 normal=math.normalizesafe(old.Fence[1]-old.Fence[0]);
            float angle=math.degrees(math.acos(math.clamp(math.dot(axis,other),-1f,1f)));
            float station=math.dot(old.Fence[0]-node,axis);
            float depth=math.distance(old.Fence[0],old.Fence[1]);
            var lots=m_OutwardSurveyFeatures.Where(f=>f.Kind==PlatKind.LandfillBuilding && f.Polygon!=null).ToList();
            if(!clipped)
            {
                Mod.log.Info($"FAN_CHECK {label} node={node} angle={angle:F2} station={station:F2} depth={depth:F2}");
                foreach(var lot in lots) Mod.log.Info($"FAN_LOT {label} blend={lot.TerrainBlendWidth} polygon={string.Join(" ",lot.Polygon)}");
            }
            if(angle<.1f || depth<2 || station<=.05f || station>math.max(12f,depth*2.5f)) {
                Mod.log.Info($"FAN_KEEP {label} reason=degenerate or remote end"); return;
            }
            // At a re-entrant node the bisector can enter the adjacent face.
            // Search straight returns only, with the same clearance review.
            if (!clipped && math.dot(normal,other)>.0001f) {
                clipped=true;
                setback=1.25f;
                if(station<=setback+1f) return;
                Mod.log.Info($"RETURN_STRAIGHT {label} angle={angle:F2}");
            }
            int qi=stage.Quotes.FindIndex(q=>q.Location==edge+1);
            if(qi<0) return;
            var system=World.GetExistingSystemManaged<TerrainSystem>();
            var terrain=system.GetHeightData(waitForPending:true);
            if(!terrain.isCreated) return;
            // Half of the exterior turn is well-defined even at 180 degrees.
            float sweep=math.radians((180f-angle)*.5f);
            float2 ray=normal*math.cos(sweep)-axis*math.sin(sweep);
            float ratio=DraftRatio(draft.Choices[edge*3+1]);
            float blend=math.min(depth,math.distance(old.Fence[0],old.Fence[old.Fence.Length-1])*.4f);
            float reach=station+blend;
            float Ground(float2 p)=>TerrainUtils.SampleHeight(ref terrain,new float3(p.x,0,p.y));
            // Estimate the rising face at the boundary from the measured
            // bank just beyond the old taper, excluding the crest and toe.
            var heights=new List<float>();
            foreach(var cell in stage.Cells.Values)
            {
                if(cell.Operation!=edge+1 || cell.Units<=0) continue;
                var delta=(float2)cell.Pixel/terrain.scale.xz-terrain.offset.xz-node;
                float s=math.dot(delta,axis), d=math.dot(delta,normal);
                if(s<station+.6f*blend || s>reach+12 || d<1 || d>.85f*depth) continue;
                heights.Add(cell.Height+cell.Units/terrain.scale.y+d/ratio);
            }
            // A shared corner can own the sample band on a short straight.
            // Recover the reference height only. Never replay pre-join edits.
            if(heights.Count<3 && stage.StraightBanks.TryGetValue(edge,out var bank))
            {
                heights.Clear();
                // The joined fence can reach past the opposite end of the
                // measured straight. Sample the actual bank in edge coordinates.
                float2 outward=new float2(-axis.y,axis.x);
                if(math.dot(outward,normal)<0) outward=-outward;
                ReadGradingEdgeRange(draft.Choices[edge*3+2],math.distance(ring[edge],ring[next]),out float startM,out float endM);
                float span=endM-startM;
                var measured=new List<float>();
                foreach(var cell in bank)
                {
                    if(cell.Operation!=edge+1 || cell.Units<=0) continue;
                    var delta=(float2)cell.Pixel/terrain.scale.xz-terrain.offset.xz-node;
                    float s=math.dot(delta,axis), d=math.dot(delta,outward);
                    if(d<1 || d>.85f*depth) continue;
                    float h=cell.Height+cell.Units/terrain.scale.y+d/ratio;
                    measured.Add(h);
                    if(s>=station+.15f*span && s<=station+.8f*span) heights.Add(h);
                }
                if(heights.Count<3) heights=measured;
                if(!clipped || setback<=1.25f) Mod.log.Info($"FAN_REFERENCE {label} originalSamples={heights.Count} available={measured.Count} span={span:F2} oldBlend={blend:F2}");
                blend=math.min(blend,.4f*span);
                reach=station+blend;
                normal=outward;
                ray=normal*math.cos(sweep)-axis*math.sin(sweep);
            }
            if(heights.Count<3) {Mod.log.Info($"FAN_KEEP {label} reason=insufficient reference samples");return;}
            heights.Sort();
            float top=heights[heights.Count/2];
            var shore=new CornerShoreline();
            var water=World.GetExistingSystemManaged<WaterSystem>();
            string reason="no clear extension";
            // Try the bisector first. When the building blocks the corner, slide
            // the entire return along the edge, including the inner grading mask.
            // Every narrower toe at this station still needs the same anchor.
            float2 anchor=node+axis*setback;
            // A protected entrance can block the root without blocking the
            // outer bisector. Leave the lot along the normal, then turn back
            // toward the true node ray. Re-entrant turns stay straight.
            bool wrap=clipped && math.dot(normal,other)<=.0001f && sweep>.01f && station>2f;
            bool accepted=false;
            int resume=stage.RetryFanTrial,trialNumber=0;
            stage.RetryFanTrial=0;
            var budget=System.Diagnostics.Stopwatch.StartNew();
            // Positive trials aim at the node's ray. Negative trials stop
            // between the safe straight return and the node normal.
            foreach(float arcShare in wrap?new[]{1f,.875f,.75f,.5f,.25f,.125f,-1f,-.75f,-.5f,-.25f,-.125f,0f}:new[]{clipped?0f:1f})
            foreach(float fraction in wrap && arcShare!=0 ? new[]{1f,.85f,.75f,.70f,.625f,.5f,.375f,.25f}:new[]{1f,.75f,.5f,.25f})
            foreach(bool followRay in wrap && arcShare==1f && fraction>=.5f ? new[]{true,false}:new[]{false})
            {
                if(trialNumber++<resume) continue;
                if(wrap && trialNumber>resume+1 && budget.ElapsedMilliseconds>=10)
                {
                    stage.RetryFanTrial=trialNumber-1;
                    stage.RetryReturn=setback;
                    stage.NextIsolated--;
                    return;
                }
                try
                {
                    float radius=depth*fraction;
                    // The existing anchor already passed the stock-lane gap check.
                    // Keep it where the old return is close to the node.
                    bool near=station<2f;
                    var fan=new List<float2>{clipped?anchor:near?old.Fence[0]:node+axis*1.25f};
                    bool partial=arcShare<0;
                    float turn=partial?0:sweep*arcShare;
                    bool curved=clipped && arcShare!=0;
                    float2 lead=anchor+normal*(radius*math.cos(turn)*(partial?.68f:.93f));
                    // Near a right-angle frontage run alongside the lot, away
                    // from its rear edge, before sweeping into the shoulder.
                    if(curved && !partial && math.dot(axis,other)>0 && math.dot(normal,other)<-.5f)
                        lead=anchor-other*math.distance(lead,anchor);
                    if(curved) fan.Add(lead);
                    int steps=math.clamp((int)math.floor(radius*turn/3f),curved?1:0,10);
                    if(partial) steps=0;
                    if(curved) steps=math.max(1,math.min(steps,old.Surface.Capacity-old.Fence.Length-5));
                    bool rounded=curved && !partial && turn>.08f && steps>=4;
                    float2 aim=node+ray*radius;
                    if(rounded)
                    {
                        // Trim the sharp tip inside the checked sector. The two
                        // handles follow the incoming rail and the outgoing bank.
                        float2 end=node+normal*radius;
                        float2 tip=node+(normal*math.cos(turn)-axis*math.sin(turn))*radius;
                        float2 control=math.lerp(lead,tip,.92f);
                        // Round the approach as well as the toe. A straight
                        // lead followed by a reverse turn makes a pointed spur.
                        if(math.dot(lead-anchor,control-lead)<0f && math.distance(lead,anchor)>12f)
                        {
                            float2 bend=lead;
                            fan[1]=math.lerp(anchor,bend,.72f);
                            lead=math.lerp(bend,control,.24f);
                            fan.Add(.25f*fan[1]+.5f*bend+.25f*lead);
                            fan.Add(lead);
                            steps=math.max(4,steps-2);
                        }
                        float2 tangent=math.normalizesafe(old.Fence[1]-end);
                        float2 back=end-tangent*math.min(.48f*math.distance(lead,tip),.65f*math.distance(lead,end));
                        for(int k=1;k<=steps+1;k++)
                        {
                            float t=(float)k/(steps+1),u=1f-t;
                            if(followRay)
                            {
                                // Round the bisector at a shared tangent, preserving the
                                // existing clearance checks and the gentler fallback.
                                // A narrow turn needs a broad tangent across the far end.
                                // Apply this only to tight isolated turns, before checking
                                // the surface, fence, terrain cells and material volume.
                                float tight=math.smoothstep(.45f,.95f,turn);
                                float2 middle=math.lerp(tip,(lead+end)*.5f,.14f+.16f*tight);
                                float2 handle=(end-lead)*(.115f+.17f*tight);
                                bool first=t<=.5f;
                                float s=first?t*2f:t*2f-1f,v=1f-s;
                                fan.Add(first?v*v*v*lead+3f*v*v*s*math.lerp(lead,control,.55f)+3f*v*s*s*(middle-handle)+s*s*s*middle:
                                    v*v*v*middle+3f*v*v*s*(middle+handle)+3f*v*s*s*back+s*s*s*end);
                            }
                            else fan.Add(u*u*u*lead+3f*u*u*t*control+3f*u*t*t*back+t*t*t*end);
                        }
                    }
                    else for(int step=0;step<=steps;step++)
                    {
                        float a=steps==0?turn:turn*(1f-(float)step/steps);
                        float2 center=partial?anchor+axis*setback*arcShare:curved?node:anchor;
                        fan.Add(center+(normal*math.cos(a)-axis*math.sin(a))*radius);
                    }
                    if(near && fan.Count>2 && math.distance(fan[fan.Count-1],old.Fence[1])<2f)
                        fan.RemoveAt(fan.Count-1);
                    if(math.distance(fan[fan.Count-1],old.Fence[1])<.15f) return;
                    fan.Add(old.Fence[1]);
                    // Close the clearance polygon at the anchor for a short return.
                    if(!near) fan.Add(old.Fence[0]);
                    float distance=shore.Clearance(water,fan);
                    if(distance<CornerShoreline.Target) {reason=$"water {distance:F2}m"; continue;}
                    if(old.Fence.Length+fan.Count-(near?0:1)>old.Surface.Capacity)
                    { reason="surface vertex capacity"; continue; }
                    var candidate=old;
                    candidate.Fence.Clear();
                    for(int i=0;i<fan.Count-(near?0:1);i++) candidate.Fence.Add(fan[i]);
                    for(int i=2;i<old.Fence.Length;i++) candidate.Fence.Add(old.Fence[i]);
                    candidate.Surface.Clear();
                    var lap=clipped?anchor+axis*.75f-normal*LandfillOutwardCornerGrade.DirtLap:near?old.Surface[0]:node+axis*2f-normal*LandfillOutwardCornerGrade.DirtLap;
                    if(lots.Any(f=>PlatReceiverIntersects(f,lap,1.42f))) lap=anchor+axis*2f-normal*.25f;
                    candidate.Surface.Add(lap);
                    foreach(var p in candidate.Fence) candidate.Surface.Add(p);
                    candidate.Surface.Add(old.Surface[old.Surface.Length-1]);
                    if(atEnd) Reverse(ref candidate);
                    var trial=new List<LandfillCornerFinish>(stage.Surfaces);
                    trial[index]=candidate;
                    _=LandfillOutwardFenceRoute.ReadSubsections(EntityManager,area,ring,trial);
                    float2 low=node, high=node;
                    foreach(var p in fan.Concat(new[]{node+axis*reach+normal*depth,node+axis*reach-normal*22f,node-normal*22f}))
                    {low=math.min(low,p); high=math.max(high,p);}
                    int2 lo=(int2)math.floor((low+terrain.offset.xz)*terrain.scale.xz);
                    int2 hi=(int2)math.ceil((high+terrain.offset.xz)*terrain.scale.xz);
                    if(math.any(lo<1)||math.any(hi>=terrain.resolution.xz-1)||
                        (long)(hi.x-lo.x+1)*(hi.y-lo.y+1)>12000) return;
                    var surface=new List<float2>(); foreach(var vertex in candidate.Surface) surface.Add(vertex);
                    var changed=new Dictionary<int2,LandfillOutwardGradeCell>();
                    long deltaUnits=0;
                    int wingSamples=0;
                    float wingPeak=0;
                    float guard=math.length(1f/terrain.scale.xz);
                    for(int z=lo.y;z<=hi.y;z++)
                    for(int x=lo.x;x<=hi.x;x++)
                    {
                        var pixel=new int2(x,z);
                        var p=(float2)pixel/terrain.scale.xz-terrain.offset.xz;
                        var v=p-node;
                        float s=math.dot(v,axis), d=math.dot(v,normal);
                        if(s>=reach || d < -22f || math.length(v)<guard ||
                            (!rounded && clipped && s<=setback && (!curved || d<=math.dot(lead-anchor,normal)))) continue;
                        // A rail can touch the lot, but leave its entire native
                        // smoothing apron and access terrain at surveyed height.
                        if(OutwardSurveyConflict(lots,p,.5f*guard)!=null) continue;
                        bool inside=LandfillOutwardCornerGrade.InsideRing(ring,p);
                        if(inside && (s<0 || d>0 || math.length(v-other*math.max(0,math.dot(v,other)))<=guard)) continue;
                        if(!inside && (d<0 || !LandfillOutwardCornerGrade.InsideRing(surface,p))) continue;
                        if(stage.Cells.TryGetValue(pixel,out var prior) && (prior.Operation!=edge+1 || prior.Units<0)) continue;
                        float ground=Ground(p);
                        float radial=s<0?math.length(v):math.max(0,d);
                        float width=math.lerp(radius,depth,math.saturate((s-setback)/math.max(1,station-setback)));
                        // Use distance to the bisector ray on both sides of the node.
                        // The old return station should not flatten a long corner.
                        float side=clipped?s-setback:math.length(v-ray*math.max(0,math.dot(ray,v)));
                        // Behind the anchor the distance to the *endpoint*
                        // grows with inset, even on the protected lot line.
                        // Preserve the straight bank until the turn actually starts.
                        if(curved && d>math.dot(lead-anchor,normal))
                        {
                            float2 leg=fan[2]-lead;
                            side=math.min(math.distance(p,anchor+normal*math.clamp(d,0f,math.distance(anchor,lead))),
                                math.distance(p,lead+leg*math.saturate(math.dot(p-lead,leg)/math.max(.001f,math.lengthsq(leg)))));
                        }
                        float taper=math.smoothstep(guard,math.max(guard+1,math.min(reach-setback,depth*1.25f)),side);
                        float toe=1f-math.smoothstep(width-guard*2,width-guard,radial);
                        float join=1f-math.smoothstep(station+.45f*blend,reach,s);
                        float baseLift=math.max(0,top-(s<0?radial:d)/ratio-ground)*taper*toe*(1-math.smoothstep(8f,22f,-d));
                        if(rounded && !inside && d>0)
                        {
                            // Blend the original bank into a slope measured from
                            // the actual rail. Exclude the polygon closing chord.
                            float rail=float.MaxValue;
                            for(int j=1;j<fan.Count-1;j++)
                            {
                                float2 a=fan[j-1],ab=fan[j]-a;
                                rail=math.min(rail,math.distance(p,a+ab*math.saturate(math.dot(p-a,ab)/math.max(.001f,math.lengthsq(ab)))));
                            }
                            float run=math.max(0,rail-guard);
                            float face=math.max(0,top-d/ratio-ground);
                            float flank=run/math.clamp(ratio*.45f,3f,5f);
                            float ramp=math.min(face,flank)*math.smoothstep(0,guard*2,run);
                            // Ease both the crest tie-in and the change of limiting slope.
                            float softness=math.min(1.5f,math.min(face,flank));
                            if(softness>.001f)
                            {
                                float overlap=math.max(0,softness-math.abs(face-flank));
                                ramp=math.max(0,ramp-.25f*overlap*overlap/softness);
                            }
                            baseLift=math.lerp(baseLift,ramp,math.smoothstep(0,math.max(8f,guard*3),d));
                            if(s<=setback && baseLift>.05f) {wingSamples++;wingPeak=math.max(wingPeak,baseLift);}
                        }
                        if(lots.Count!=0 && OutwardSurveyConflict(lots,p,.5f*guard+10f)!=null)
                        {
                            float clear=0;
                            for(int j=1;j<=10 && OutwardSurveyConflict(lots,p,.5f*guard+j)==null;j++) clear=j;
                            baseLift*=math.smoothstep(0,10,clear);
                        }
                        int lift=(int)math.round(math.lerp((float)prior.Units,baseLift*terrain.scale.y,join));
                        if(lift<=prior.Units) continue;
                        if(lift>=2048) throw new InvalidOperationException("height limit");
                        deltaUnits+=lift-prior.Units;
                        changed[pixel]=new LandfillOutwardGradeCell{Pixel=pixel,Height=ground,Units=lift,Operation=edge+1};
                    }
                    if(changed.Count==0) {reason="no extra fill"; continue;}
                    var raw=LandfillOutwardTerrainPatch.ReadCells(system,changed.Keys);
                    var cells=changed.Values.Select(c=>{ c.RawBefore=raw[c.Pixel];return c; }).ToArray();
                    reason=ReviewOutwardGround(cells,candidate,ref terrain,m_OutwardSurveyFeatures,out _,cells.Sum(c=>(long)c.Units),true);
                    if(reason.Length>0) continue;
                    var quote=stage.Quotes[qi];
                    double volume=deltaUnits/((double)terrain.scale.x*terrain.scale.y*terrain.scale.z);
                    quote.Volume+=volume;
                    stage.Quotes[qi]=quote;
                    foreach(var cell in cells) stage.Cells[cell.Pixel]=cell;
                    stage.Surfaces[index]=candidate;
                    accepted=true;
                    if(rounded) Mod.log.Info($"FAN_ROUND {label} wingSamples={wingSamples} peakLiftM={wingPeak:F2} turns={steps+1} nearestTargetM={fan.Min(p=>math.distance(p,aim)):F2}");
                    if(clipped) Mod.log.Info($"RETURN_EXTENDED {label} oldM={station:F2} newM={setback:F2} gainM={station-setback:F2} depthM={radius:F2}");
                    var toePoint=rounded?fan.OrderBy(p=>math.distancesq(p,aim)).First():fan[curved?2:1];
                    Mod.log.Info($"FAN_ACCEPT {label} radius={radius:F2} share={fraction:F2} requestedSweepDeg={math.degrees(turn):F2} targetDeg={math.degrees(sweep):F2} bisector={ray} toe={toePoint} toeSetback={math.dot(toePoint-node,axis):F2} water={distance:F2} cells={cells.Length} extraM3={volume:F1}");
                    return;
                }
                catch(InvalidOperationException e){ reason=e.Message; }
                finally
                {
                    if(wrap && !accepted && (arcShare==1f || fraction==.75f))
                        Mod.log.Info($"FAN_PROBE {label} setback={setback:F2} arc={arcShare:F3} depth={fraction:F3} reason={reason}");
                }
            }
            // Yield between stations. Skip anchors already known to hit a protected footprint.
            float stride=math.max(1f,station/96f);
            float probe=clipped?setback+stride:.75f;
            if(!clipped) Mod.log.Info($"RETURN_SEARCH {label} reason={reason} step={stride:F2}");
            while(probe<=station-1f && OutwardSurveyConflict(m_OutwardSurveyFeatures,node+axis*probe,.5f,true)!=null)
                probe+=stride;
            if(probe<=station-1f)
            {
                stage.RetryReturn=probe;
                stage.NextIsolated--;
                return;
            }
            Mod.log.Info($"FAN_KEEP {label} reason={reason}");
        }
    }
}
