using System;
using System.Linq;
using System.Collections.Generic;
using Game.Areas;
using Game.Common;
using Game.Prefabs;
using Game.Rendering;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    public struct LateShoulder:IComponentData,Colossal.Serialization.Entities.ISerializable
    {
        public Entity Facility;
        public void Serialize<T>(T w) where T:Colossal.Serialization.Entities.IWriter=>w.Write(Facility);
        public void Deserialize<T>(T r) where T:Colossal.Serialization.Entities.IReader=>r.Read(out Facility);
    }
    internal sealed class LateApron
    {
        internal float2 Origin, Along, Normal;
        internal float Start, End, Depth;
        internal float X(float2 p)=>math.dot(p-Origin,Along);
        internal float Y(float2 p)=>math.dot(p-Origin,Normal);
        internal (double Station,LandfillOutwardCornerGrade.OutwardProfile Fit)[] Profiles;
        internal float Blend(float x){
            float run=math.min(24f,(End-Start)*.25f);
            return (float)LandfillOutwardCornerGrade.SmoothOutward(math.min(x-Start,End-x)/run);
        }
        internal float Width(float x)=>Depth*Blend(x);
        internal float[] Stations(){
            int count=(int)math.ceil((End-Start)/3f);
            return Enumerable.Range(0,count+1).Select(i=>math.lerp(Start,End,i/(float)count)).ToArray();
        }
        internal float2 Point(float x,float y)=>Origin+Along*x+Normal*y;
        internal float Area=>Depth*(End-Start-math.min(24f,(End-Start)*.25f));
    }

    public partial class LandfillSurfacePrototype
    {
        internal LateApron PendingApron;
        private List<float3> LateOutline(Entity cover,LateApron a)
        {
            var nodes=EM.GetBuffer<Node>(cover,true);
            int count=nodes.Length;
            var result=new List<float3>();
            var grid=m_Terrain.GetHeightData(waitForPending:true);
            float covered=0;
            for(int i=0;i<count;i++){
                float3 p=nodes[i].m_Position;
                float3 q=nodes[(i+1)%count].m_Position;
                float x=a.X(p.xz),z=a.X(q.xz);

                if(math.abs(a.Y(p.xz))>1||math.abs(a.Y(q.xz))>1||math.abs(z-x)<.01f){
                    result.Add(p);continue;
                }
                covered+=math.max(0,math.min(math.max(x,z),a.End)-math.max(math.min(x,z),a.Start));
                void Add(float t){
                    float2 point=a.Point(t,a.Width(t)+math.lerp(a.Y(p.xz),a.Y(q.xz),(t-x)/(z-x)));
                    var v=new float3(point.x,0,point.y);
                    v.y=TerrainUtils.SampleHeight(ref grid,v);
                    result.Add(v);
                }
                Add(x);
                var breaks=a.Stations();
                if(z<x)Array.Reverse(breaks);
                foreach(float t in breaks)if(t>math.min(x,z)+.01f&&t<math.max(x,z)-.01f)Add(t);
            }
            Require(math.abs(covered-(a.End-a.Start))<.2f,$"Grass boundary follows {covered:F1} m of the proposed {a.End-a.Start:F1} m extension.");
            return result;
        }
        private Entity LateCover(Entity site){
            using var covers=m_Covers.ToEntityArray(Allocator.Temp);
            foreach(var c in covers)if(EM.GetComponentData<LandfillTestCover>(c).Facility==site&&Live(c))return c;
            throw new InvalidOperationException("No finished cap.");
        }
        internal Action PrepareApron(Entity site,Entity area,LateApron a,HashSet<Entity> affected=null){
            if(a==null)return null;
            var cover=LateCover(site);
            LateOutline(cover,a);
            var grid=m_Terrain.GetHeightData(waitForPending:true);
            var updates=new List<(Entity lane,Game.Net.Curve old,Game.Net.Curve next)>();
            float3 Move(float3 v){
                float d=a.Width(a.X(v.xz));
                if(d<=.001f||math.abs(a.Y(v.xz))>2)return v;
                v.xz+=a.Normal*d;
                v.y=TerrainUtils.SampleHeight(ref grid,v);
                return v;
            }
            float length=0;
            foreach(var lane in ParkRails(area)){
                if(!Live(lane)||!EM.HasComponent<LandfillRailStyle>(lane)||!EM.HasComponent<Game.Net.Curve>(lane)||
                    !EM.HasComponent<Owner>(lane)||EM.GetComponentData<Owner>(lane).m_Owner!=area)continue;
                var old=EM.GetComponentData<Game.Net.Curve>(lane);
                var b=old.m_Bezier;
                if(math.max(math.abs(a.Y(b.a.xz)),math.abs(a.Y(b.d.xz)))>2)continue;
                float x=a.X(b.a.xz),z=a.X(b.d.xz);
                float span=math.min(math.max(x,z),a.End)-math.max(math.min(x,z),a.Start);
                if(span<=0)continue;
                if(EM.HasComponent<ParkExteriorRail>(lane)){
                    var saved=EM.GetComponentData<ParkExteriorRail>(lane).Original;
                    Require(math.distancesq(b.a.xz,saved.a.xz)<.04f&&math.distancesq(b.d.xz,saved.d.xz)<.04f,
                        "Restore the exterior fence in Parks tools before extending this edge.");
                }
                length+=span;
                var next=old;
                b.a=Move(b.a);b.b=Move(b.b);b.c=Move(b.c);b.d=Move(b.d);
                next.m_Bezier=b;next.m_Length=Colossal.Mathematics.MathUtils.Length(b);
                affected?.Add(lane);
                updates.Add((lane,old,next));
            }
            Require(math.abs(length-(a.End-a.Start))<2,$"Exterior fence follows {length:F1} m of the proposed {a.End-a.Start:F1} m extension.");
            return ()=>{
                try{
                    foreach(var entry in updates){
                        EM.SetComponentData(entry.lane,entry.next);
                        if(EM.HasComponent<ParkExteriorRail>(entry.lane))
                            EM.SetComponentData(entry.lane,new ParkExteriorRail{Original=entry.next.m_Bezier});
                    }

                    Mod.log.Info($"LATE_EXTENSION panels={updates.Count} boundary={length:F1} depth={a.Depth:F1}");
                }catch{
                    foreach(var entry in updates){
                        EM.SetComponentData(entry.lane,entry.old);
                        if(EM.HasComponent<ParkExteriorRail>(entry.lane))
                            EM.SetComponentData(entry.lane,new ParkExteriorRail{Original=entry.old.m_Bezier});
                    }
                    throw;
                }
            };
        }
        private Entity lateSwapSite,latePiece;
        private bool lateToGrass;
        private List<float3> lateShape;
        private string lateFailure;
        private double lateDeadline;
        private bool CreatingExtension => lateSwapSite!=Entity.Null&&!lateToGrass;
        private Entity PendingDirt(Entity site){
            using var q=EM.CreateEntityQuery(ComponentType.ReadOnly<LateShoulder>(),ComponentType.ReadOnly<LateWorkPart>(),
                ComponentType.Exclude<Deleted>(),ComponentType.Exclude<Temp>());
            using var parts=q.ToEntityArray(Allocator.Temp);
            foreach(var c in parts)if(EM.GetComponentData<LateShoulder>(c).Facility==site)return c;
            return Entity.Null;
        }
        internal void RecoverLateGrass(Entity site){
            try{
                if(PendingDirt(site)==Entity.Null)return;
                bool sent=false;
                LateCoverReady(site,true,ref sent);
                Mod.log.Info($"LATE_SURFACE restoring grass site={site}");
            }catch(Exception ex){Mod.log.Warn("LATE_SURFACE recovery "+ex.Message);}
        }
        internal bool LateCoverReady(Entity site,bool grass,ref bool sent){
            if(sent){
                if(lateSwapSite!=Entity.Null)return false;
                if(lateFailure!=null)throw new InvalidOperationException(lateFailure);
                Require(TryResolveCover(grass?CoverKind.Grass:CoverKind.Dirt,out var expected)&&IsCover(latePiece,expected)&&
                    EM.GetComponentData<LateShoulder>(latePiece).Facility==site,"The extension was not verified.");
                return true;
            }
            Require(!Busy&&!HasTimedStage&&lateSwapSite==Entity.Null,"Another surface tool is busy.");
            var cover=LateCover(site);
            Require(TryResolveCover(CoverKind.Grass,out var prefab)&&IsCover(cover,prefab)&&EM.GetComponentData<LandfillCappingPlan>(site).Cover==cover&&
                Matches(cover,Ring(Source(site))),"The current cap changed. Survey again.");
            var dirt=PendingDirt(site);
            if(grass){
                if(dirt==Entity.Null&&PendingApron==null)return true;
                Require(dirt!=Entity.Null,"The dirt extension is missing.");
                lateShape=Ring(dirt);
            }else{
                Require(dirt==Entity.Null,"Restore the previous shoulder first.");
                if(PendingApron==null)return true;
                var a=PendingApron;
                lateShape=new List<float3>();
                foreach(float x in a.Stations()){
                    var point=a.Point(x,a.Width(x));
                    lateShape.Add(new float3(point.x,0,point.y));
                }
                // The closing segment runs straight along the existing boundary.
                Require(TryResolveGradingDirt(out var soil),"No grading dirt available.");
                Validate(lateShape,soil);
            }
            lateFailure=null;lateToGrass=grass;lateSwapSite=site;
            lateDeadline=UnityEngine.Time.realtimeSinceStartupAsDouble+ToolAllowance(site);
            StartNextCover(site,grass?dirt:cover,grass?CoverKind.Dirt:CoverKind.Grass,1);
            sent=true;
            return false;
        }
        private void FinishLateSwap(){
            latePiece=m_Candidate;
            if(!lateToGrass)EM.AddComponentData(m_Candidate,new LateWorkPart());
            Mod.log.Info($"LATE_SURFACE verified site={lateSwapSite} grass={lateToGrass} extension={m_Candidate} old={m_ReplacingCover} main={LateCover(lateSwapSite)}");
            lateSwapSite=Entity.Null;lateShape=null;
            if(lateToGrass)PendingApron=null;
        }
        private void StopLateSwap(string reason){
            if(lateSwapSite==Entity.Null)return;
            lateFailure=reason;lateSwapSite=Entity.Null;lateShape=null;
        }
    }
}