using System;
using System.Linq;
using System.Collections.Generic;
using Colossal.Serialization.Entities;
using Game.Areas;
using Game.Common;
using Game.Tools;
using Game.Prefabs;
using Game.Simulation;
using Game.Rendering;
using Unity.Entities;
using Unity.Collections;
using Unity.Mathematics;
namespace LANDFILLLIFECYCLE
{
    [InternalBufferCapacity(0)]
    public struct LandfillJoinedPoint:IBufferElementData,ISerializable
    {
        internal float3 Position;
        internal bool Native;
        public void Serialize<T>(T w) where T:IWriter {w.Write(Position);w.Write(Native);}
        public void Deserialize<T>(T r) where T:IReader {r.Read(out Position);r.Read(out Native);}
    }

    public partial class LandfillSurfacePrototype
    {
        private bool JoinedMatches(Entity cover,List<float3> native)
        {
            var stored=EM.GetBuffer<LandfillJoinedPoint>(cover,true);
            var live=EM.GetBuffer<Node>(cover,true);
            int a=0,b=0;
            foreach(var x in stored)
                if(x.Native)
                {
                    if(a>=native.Count || !(math.distancesq(native[a++].xz,x.Position.xz)<.0001f)) return false;
                }
                else if(b>=live.Length || !(math.distancesq(live[b++].m_Position.xz,x.Position.xz)<.0001f)) return false;
            return a==native.Count && b==live.Length;
        }

        private void HideJoinedPieces(Entity site,bool hide)
        {
            using var q=EM.CreateEntityQuery(ComponentType.ReadOnly<LandfillExteriorCover>(),ComponentType.Exclude<Deleted>(),ComponentType.Exclude<Temp>());
            using var pieces=q.ToEntityArray(Allocator.Temp);
            foreach(var e in pieces)
            {
                if(EM.GetComponentData<LandfillExteriorCover>(e).Facility!=site || EM.HasComponent<Owner>(e)||EM.HasComponent<Storage>(e)) continue;
                if(hide) EM.AddComponent<Hidden>(e); else EM.RemoveComponent<Hidden>(e);
                EM.AddComponent<BatchesUpdated>(e);
            }
        }

        private void UnjoinGrass(Entity site)
        {
            using var q=EM.CreateEntityQuery(ComponentType.ReadOnly<LandfillJoinedPoint>(),ComponentType.ReadOnly<LandfillTestCover>());
            using var covers=q.ToEntityArray(Allocator.Temp);
            foreach(var cover in covers)
            {
                if(EM.GetComponentData<LandfillTestCover>(cover).Facility!=site) continue;
                var original=EM.GetBuffer<LandfillJoinedPoint>(cover,true);
                var nodes=EM.GetBuffer<Node>(cover);
                nodes.Clear();
                foreach(var p in original) if(p.Native) nodes.Add(new Node(p.Position,float.MinValue));
                EM.RemoveComponent<LandfillJoinedPoint>(cover);
                EM.AddComponent<Updated>(cover);
            }
            HideJoinedPieces(site,false);
        }

        // Splice connected shoulder chains into the native cover only. The
        // storage area and the rollback geometry remain independent.
        private void JoinGrass(Entity site,Entity area,Entity cover)
        {
            if(!EM.HasBuffer<LandfillParkRevision>(site)||EM.HasBuffer<LandfillJoinedPoint>(cover)) return;
            var revisions=EM.GetBuffer<LandfillParkRevision>(site,true);
            if(revisions.Length==0)return;
            var h=revisions[revisions.Length-1];
            if(h.Area!=area || !EM.HasComponent<LandfillPreparationProject>(site) ||
               EM.GetComponentData<LandfillPreparationProject>(site).Revision!=h.Revision ||
               !ValidParkRange<LandfillParkPath>(site,h.Paths)) return;
            var paths=EM.GetBuffer<LandfillParkPath>(site,true);
            var groups=new Dictionary<int,List<float2>>();
            for(int k=h.Paths.x;k<h.Paths.x+h.Paths.y;k++)
            {
                var p=paths[k]; if(p.Kind!=3) continue;
                if(!groups.TryGetValue(p.Piece,out var g)) groups[p.Piece]=g=new List<float2>();
                g.Add(p.Point);
            }
            if(groups.Count==0)return;
            using(var q=EM.CreateEntityQuery(ComponentType.ReadOnly<LandfillExteriorCover>(),ComponentType.Exclude<Deleted>(),ComponentType.Exclude<Temp>()))
            using(var pieces=q.ToEntityArray(Allocator.Temp))
            {
                int count=0;
                foreach(var e in pieces) if(EM.GetComponentData<LandfillExteriorCover>(e).Facility==site)
                {
                    if(EM.HasComponent<Hidden>(e)||EM.HasComponent<Owner>(e)||EM.HasComponent<Storage>(e)||
                       EM.GetComponentData<PrefabRef>(e).m_Prefab!=EM.GetComponentData<PrefabRef>(cover).m_Prefab)return;
                    count++;
                }
                if(count!=groups.Count)return;
            }
            var chains=groups.Values.ToList();
            bool joined=true;
            while(joined)
            {
                joined=false;
                for(int i=0;i<chains.Count&&!joined;i++)
                for(int j=0;j<chains.Count;j++)
                {
                    if(i==j || math.distance(chains[i].Last(),chains[j][0])>.05f)continue;
                    chains[i].AddRange(chains[j].Skip(1));chains.RemoveAt(j);joined=true;break;
                }
            }
            var original=Ring(area);
            var outline=original.Select(p=>p.xz).ToList();
            int n=outline.Count;
            float Station(float2 p)
            {
                float closest=.25f,at=-1;
                for(int i=0;i<n;i++)
                {
                    var a=outline[i];var v=outline[(i+1)%n]-a;
                    float t=math.saturate(math.dot(p-a,v)/math.max(.0001f,math.lengthsq(v)));
                    float dist=math.distance(a+t*v,p);
                    if(dist<closest){closest=dist;at=i+t;}
                }
                if(at<0)throw new InvalidOperationException("Open shoulder endpoint. Separate grass retained.");
                return at;
            }
            var loop=new List<float2>();
            if(chains.Count==1 && math.distance(chains[0][0],chains[0].Last())<.05f)
                loop.AddRange(chains[0].Take(chains[0].Count-1));
            else
            {
                var runs=chains.Select(c=>(from:Station(c[0]),to:Station(c.Last()),path:c)).OrderBy(x=>x.from).ToArray();
                for(int i=0;i<runs.Length;i++)
                {
                    var r=runs[i];loop.AddRange(r.path);
                    float end=r.to<r.from?r.to+n:r.to;
                    float next=i+1<runs.Length?runs[i+1].from:runs[0].from+n;
                    if(end>next+.0001f)throw new InvalidOperationException("Overlapping chain intervals");
                    for(int j=(int)math.floor(end)+1;j<next-.0001f;j++)loop.Add(outline[j%n]);
                }
            }
            int m=loop.Count;
            if(m<3||m>256)return;
            float Cross(float2 a,float2 b)=>a.x*b.y-a.y*b.x;
            double AreaOf(List<float2> ring)
            {
                double sum=0;for(int i=1;i+1<ring.Count;i++)sum+=Cross(ring[i]-ring[0],ring[i+1]-ring[0]);
                return sum*.5;
            }
            double areaM=Math.Abs(AreaOf(loop));
            if(Math.Abs(areaM-h.FinishedArea)>Math.Max(4,h.FinishedArea*.0025))
                throw new InvalidOperationException($"Perimeter mismatch {areaM:F1}/{h.FinishedArea:F1}");
            if(AreaOf(loop)*AreaOf(outline)<0)loop.Reverse();
            for(int i=0;i<m;i++)
            {
                var a=loop[i];var v=loop[(i+1)%m]-a;
                if(math.length(v)<.1f)throw new InvalidOperationException("Short segment");
                for(int j=i+2;j<m;j++)
                {
                    if(i==0&&j==m-1)continue;
                    var b=loop[j];var w=loop[(j+1)%m]-b;
                    if(Cross(v,b-a)*Cross(v,b+w-a)<=0 && Cross(w,a-b)*Cross(w,a+v-b)<=0 &&
                        math.all(math.max(math.min(a,a+v),math.min(b,b+w))<=math.min(math.max(a,a+v),math.max(b,b+w))))
                        throw new InvalidOperationException("Crossing perimeter");
                }
            }
            var terrain=m_Terrain.GetHeightData(waitForPending:true);
            var result=new List<float3>();
            foreach(var p in loop)
            {
                var point=new float3(p.x,0,p.y);
                point.y=TerrainUtils.SampleHeight(ref terrain,point);
                if(!math.isfinite(point.y))return;
                result.Add(point);
            }
            var archive=EM.AddBuffer<LandfillJoinedPoint>(cover);
            foreach(var p in original)archive.Add(new LandfillJoinedPoint{Position=p,Native=true});
            foreach(var p in result)archive.Add(new LandfillJoinedPoint{Position=p});
            var nodes=EM.GetBuffer<Node>(cover);nodes.Clear();
            foreach(var p in result)nodes.Add(new Node(p,float.MinValue));
            EM.AddComponent<Updated>(cover);
            EM.AddComponent<BatchesUpdated>(cover);
            HideJoinedPieces(site,true);
            Mod.log.Info($"GRASS_JOIN site={site} sections={groups.Count} vertices={m} area={areaM:F1}");
        }
    }
}
