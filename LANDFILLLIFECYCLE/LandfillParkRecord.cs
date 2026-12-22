using System;
using System.Collections.Generic;
using System.Linq;
using Colossal.Serialization.Entities;
using Game.Simulation;
using Unity.Entities;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    // Append-only revisions. Ranges index the site's own buffers. No prefab or transient entity IDs.
    [InternalBufferCapacity(0)]
    public struct LandfillParkRevision : IBufferElementData, ISerializable
    {
        internal Entity Area;
        internal int Revision;
        internal int2 Samples, Paths, Plan;
        internal float3 Scale, Offset;
        internal float NativeArea, FinishedArea;
        internal long Capacity, Waste;
        public void Serialize<T>(T w) where T:IWriter
        {
            w.Write(Area); w.Write(Revision); w.Write(Samples); w.Write(Paths); w.Write(Plan);
            w.Write(Scale); w.Write(Offset); w.Write(NativeArea); w.Write(FinishedArea); w.Write(Capacity); w.Write(Waste);
        }
        public void Deserialize<T>(T r) where T:IReader
        {
            r.Read(out Area); r.Read(out Revision); r.Read(out Samples); r.Read(out Paths); r.Read(out Plan);
            r.Read(out Scale); r.Read(out Offset); r.Read(out NativeArea); r.Read(out FinishedArea); r.Read(out Capacity); r.Read(out Waste);
        }
    }

    [InternalBufferCapacity(0)]
    public struct LandfillParkSample : IBufferElementData, ISerializable
    {
        internal int2 Pixel;
        internal ushort Before, After;
        internal int Restrictions, Operation;
        internal float GradePercent; // -1 at incomplete stencils. Flatness alone never authorizes building.
        public void Serialize<T>(T w) where T:IWriter
        { w.Write(Pixel); w.Write(Before); w.Write(After); w.Write(Restrictions); w.Write(Operation); w.Write(GradePercent); }
        public void Deserialize<T>(T r) where T:IReader
        { r.Read(out Pixel); r.Read(out Before); r.Read(out After); r.Read(out Restrictions); r.Read(out Operation); r.Read(out GradePercent); }
    }

    [InternalBufferCapacity(0)]
    public struct LandfillParkPath : IBufferElementData, ISerializable
    {
        // 0 native ring, 1 dirt, 2 waste, 3 fence design, 4 access polygon,
        // 5 retained fence, 6 installed fence, 7 car lane, 8 connection lane, 9 pedestrian lane.
        // Kinds 5–9 are cubic control points. A connection alone does not prove vehicle access.
        internal int Kind, Piece;
        internal float2 Point;
        public void Serialize<T>(T w) where T:IWriter { w.Write(Kind); w.Write(Piece); w.Write(Point); }
        public void Deserialize<T>(T r) where T:IReader { r.Read(out Kind); r.Read(out Piece); r.Read(out Point); }
    }

    [InternalBufferCapacity(0)]
    public struct LandfillParkChoice : IBufferElementData, ISerializable
    {
        // Numeric draft wire format includes subsection ranges and mound centers/radii.
        internal byte Value;
        public void Serialize<T>(T w) where T:IWriter => w.Write(Value);
        public void Deserialize<T>(T r) where T:IReader => r.Read(out Value);
    }

    public sealed partial class LandfillPreparationSystem
    {
        internal const int ParkOwnBorderMask = 1 << (int)PlatKind.SiteFence;
        private sealed class ParkSnapshot
        {
            internal Entity Site;
            internal LandfillParkRevision Header;
            internal readonly List<LandfillParkSample> Samples = new List<LandfillParkSample>();
            internal readonly List<LandfillParkPath> Paths = new List<LandfillParkPath>();
            internal string Plan;
        }
        private ParkSnapshot m_PendingPark;
        internal void ForgetPendingPark(Entity site)
        {
            if (m_PendingPark?.Site == site) m_PendingPark=null;
        }
        private static IEnumerable<(float min,float max)> ParkIntervals(List<float2[]> rings,float y)
        {
            var spans=new List<(float a,float b)>();
            var hits=new List<float>();
            foreach(var ring in rings)
            {
                hits.Clear();
                for(int i=0;i<ring.Length;i++)
                {
                    float2 a=ring[i], b=ring[(i+1)%ring.Length];
                    if((a.y>y)==(b.y>y)) continue;
                    hits.Add(a.x+(b.x-a.x)*((y-a.y)/(b.y-a.y)));
                }
                hits.Sort();
                for(int i=1;i<hits.Count;i+=2) spans.Add((hits[i-1],hits[i]));
            }
            if(spans.Count==0) yield break;
            spans.Sort((x,y1)=>x.a.CompareTo(y1.a));
            var run=spans[0];
            for(int i=1;i<spans.Count;i++)
            {
                if(spans[i].a>run.b){ yield return run; run=spans[i]; }
                else run.b=math.max(run.b,spans[i].b);
            }
            yield return run;
        }

        // Preserve exact rings. Estimate net extra plan area on quarter-metre strips,
        // merging overlaps with the native lot and between adjacent shoulders.
        private static float ExpandedParkArea(List<float2[]> rings,float native)
        {
            if(rings.Count==1) return native;
            var original=new List<float2[]> { rings[0] };
            double extra=0;
            int lo=(int)math.floor(rings.Skip(1).SelectMany(r=>r).Min(p=>p.y)*4);
            int hi=(int)math.ceil(rings.Skip(1).SelectMany(r=>r).Max(p=>p.y)*4);
            for(int i=lo;i<hi;i++)
            {
                float y=(i+.5f)*.25f;
                foreach(var s in ParkIntervals(rings,y)) extra+=(s.max-s.min)*.25;
                foreach(var s in ParkIntervals(original,y)) extra-=(s.max-s.min)*.25;
            }
            return native+(float)Math.Max(0,extra);
        }

        private void StageParkRecord(PlatScan scan)
        {
            Entity site=scan.Site;
            var project=EntityManager.GetComponentData<LandfillPreparationProject>(site);
            var terrain=World.GetExistingSystemManaged<TerrainSystem>().GetHeightData(waitForPending:false);
            if(!terrain.isCreated || !terrain.heights.IsCreated) throw new InvalidOperationException("Wait for terrain and retry.");
            var park=new ParkSnapshot { Site=site, Plan=ReadGradingDraft(site) };
            var rings=new List<float2[]> { scan.ReviewOutline };
            void Path(int kind,int piece,IEnumerable<float2> points)
            {
                foreach(var point in points) park.Paths.Add(new LandfillParkPath{ Kind=kind, Piece=piece, Point=point });
            }
            Path(0,0,scan.ReviewOutline);
            if(scan.ReviewCornerFinish!=null)
            for(int i=0;i<scan.ReviewCornerFinish.Length;i++)
            {
                var finish=scan.ReviewCornerFinish[i];
                var ring=new List<float2>();
                foreach(var p in finish.Surface) ring.Add(p);
                if(ring.Count>=3){ rings.Add(ring.ToArray()); Path(finish.Dirt?1:2,i,ring); }
                foreach(var p in finish.Fence) park.Paths.Add(new LandfillParkPath{Kind=3,Piece=i,Point=p});
            }
            park.Header=new LandfillParkRevision { Area=scan.Area, Revision=project.Revision,
                NativeArea=project.AreaM2, FinishedArea=ExpandedParkArea(rings,project.AreaM2),
                Scale=terrain.scale, Offset=terrain.offset, Capacity=project.Capacity, Waste=project.Waste };
            var scale=terrain.scale.xz; var offset=terrain.offset.xz;
            var lo=(int2)math.floor((rings.SelectMany(r=>r).Aggregate(math.min)+offset)*scale);
            var hi=(int2)math.ceil((rings.SelectMany(r=>r).Aggregate(math.max)+offset)*scale);
            lo=math.max(lo,0); hi=math.min(hi,terrain.resolution.xz-1);
            var index=new Dictionary<int2,int>();
            for(int z=lo.y;z<=hi.y;z++)
            foreach(var span in ParkIntervals(rings,z/scale.y-offset.y))
            {
                int first=math.max(lo.x,(int)math.ceil((span.min+offset.x)*scale.x));
                int end=math.min(hi.x,(int)math.floor((span.max+offset.x)*scale.x));
                for(int x=first;x<=end;x++)
                {
                    int2 pixel=new int2(x,z);
                    if(index.ContainsKey(pixel)) continue;
                    float2 point=(float2)pixel/scale-offset;
                    ushort raw=PackParkHeight(TerrainUtils.SampleHeight(ref terrain,new float3(point.x,0,point.y)),terrain.scale.y,terrain.offset.y);
                    index.Add(pixel,park.Samples.Count);
                    park.Samples.Add(new LandfillParkSample{Pixel=pixel,Before=raw,After=raw});
                }
            }
            var ops=EntityManager.HasBuffer<LandfillGradingOperation>(site)
                ? EntityManager.GetBuffer<LandfillGradingOperation>(site,true) : default;
            for(int i=0;i<scan.ReviewOutwardCells.Length;i++)
            {
                var c=scan.ReviewOutwardCells[i];
                bool inside=index.TryGetValue(c.Pixel,out int j);
                var sample=new LandfillParkSample {Pixel=c.Pixel,Before=PackParkHeight(c.Height,terrain.scale.y,terrain.offset.y),
                    Operation=ops.IsCreated && i<ops.Length ? ops[i].Location : 0, Restrictions=inside?0:1<<30 };
                if(inside) park.Samples[j]=sample;
                else park.Samples.Add(sample);
            }
            int route=0;
            float radius=math.length(.5f/scale);
            foreach(var f in scan.Features)
            {
                if(f.Kind==PlatKind.Parcel && f.Source==scan.Area) continue;
                if(f.FacilityAccess && f.Polygon!=null) Path(4,route++,f.Polygon);
                int mask=(1<<(int)f.Kind) | (f.FacilityAccess?1<<29:0);
                int2 start=math.max(lo,(int2)math.floor((f.Bounds.min-radius+offset)*scale));
                int2 stop=math.min(hi,(int2)math.ceil((f.Bounds.max+radius+offset)*scale));
                for(int z=start.y;z<=stop.y;z++)
                for(int x=start.x;x<=stop.x;x++)
                {
                    var k=new int2(x,z);
                    if(!index.TryGetValue(k,out int j)) continue;
                    var sample=park.Samples[j];
                    if((sample.Restrictions&mask)==mask || !PlatReceiverIntersects(f,(float2)k/scale-offset,radius)) continue;
                    sample.Restrictions|=mask; park.Samples[j]=sample;
                }
            }
            m_PendingPark=park;
        }

        private int2 AppendPark<T>(Entity site,List<T> data) where T:unmanaged,IBufferElementData
        {
            var buffer=EntityManager.HasBuffer<T>(site)?EntityManager.GetBuffer<T>(site):EntityManager.AddBuffer<T>(site);
            int first=buffer.Length;
            buffer.EnsureCapacity(first+data.Count);
            foreach(var row in data) buffer.Add(row);
            return new int2(first,data.Count);
        }

        private void CaptureParkLanes(ParkSnapshot park)
        {
            var area=park.Header.Area;
            var seen=new HashSet<Entity>();
            int route=0;
            void Curve(Entity lane,int kind)
            {
                if(!EntityManager.Exists(lane) || EntityManager.HasComponent<Game.Common.Deleted>(lane) ||
                    EntityManager.HasComponent<Game.Tools.Temp>(lane) || !EntityManager.HasComponent<Game.Net.Curve>(lane) ||
                    !seen.Add(lane)) return;
                var c=EntityManager.GetComponentData<Game.Net.Curve>(lane).m_Bezier;
                foreach(var p in new[]{c.a,c.b,c.c,c.d})
                    park.Paths.Add(new LandfillParkPath{Kind=kind, Piece=route, Point=p.xz});
                route++;
            }
            if(EntityManager.HasBuffer<LandfillCornerFenceHold>(area))
                foreach(var hold in EntityManager.GetBuffer<LandfillCornerFenceHold>(area,true))
                    foreach(var lane in hold.Replacements) Curve(lane,6);
            // Site access may belong to the main building, while the perimeter
            // belongs to its storage lot. Keep connections distinct from car lanes.
            foreach(var owner in new[]{area,park.Site})
            {
                if(!EntityManager.HasBuffer<Game.Net.SubLane>(owner)) continue;
                foreach(var link in EntityManager.GetBuffer<Game.Net.SubLane>(owner,true))
                {
                    var lane=link.m_SubLane;
                    if(EntityManager.HasComponent<Game.Net.CarLane>(lane)) Curve(lane,7);
                    else if(EntityManager.HasComponent<Game.Net.ConnectionLane>(lane)) Curve(lane,8);
                    else if(EntityManager.HasComponent<Game.Net.PedestrianLane>(lane)) Curve(lane,9);
                }
            }
            if(!EntityManager.HasBuffer<Game.Net.SubLane>(area) || !EntityManager.HasComponent<Game.Prefabs.PrefabRef>(area)) return;
            var prefab=EntityManager.GetComponentData<Game.Prefabs.PrefabRef>(area).m_Prefab;
            if(!EntityManager.HasComponent<Game.Prefabs.EnclosedAreaData>(prefab)) return;
            var border=EntityManager.GetComponentData<Game.Prefabs.EnclosedAreaData>(prefab).m_BorderLanePrefab;
            foreach(var link in EntityManager.GetBuffer<Game.Net.SubLane>(area,true))
            {
                var lane=link.m_SubLane;
                if(!EntityManager.HasComponent<Game.Prefabs.PrefabRef>(lane)) continue;
                if(EntityManager.GetComponentData<Game.Prefabs.PrefabRef>(lane).m_Prefab==border) Curve(lane,5);
            }
        }

        // Preserve the save format. Only the separate grading undo buffer uses raw bed heights.
        private static ushort PackParkHeight(float height,float scale,float offset)
            => checked((ushort)math.round((height+offset)*scale));

        private void MeasureFinishedParkSurface(ParkSnapshot park)
        {
            var terrain=World.GetExistingSystemManaged<TerrainSystem>().GetHeightData(waitForPending:true);
            var scale=terrain.scale.xz;
            if(!terrain.isCreated || !terrain.heights.IsCreated || !math.all(terrain.scale==park.Header.Scale) ||
                !math.all(terrain.offset==park.Header.Offset)) throw new InvalidOperationException("Finished terrain unavailable. Retry after terrain refresh.");
            var index=new Dictionary<int2,int>();
            float maxError=0, low=float.MaxValue, high=float.MinValue;
            for(int i=0;i<park.Samples.Count;i++)
            {
                var sample=park.Samples[i];
                float2 point=(float2)sample.Pixel/scale-terrain.offset.xz;
                float height=TerrainUtils.SampleHeight(ref terrain,new float3(point.x,0,point.y));
                sample.After=PackParkHeight(height,terrain.scale.y,terrain.offset.y);
                float recorded=sample.After/terrain.scale.y-terrain.offset.y;
                maxError=math.max(maxError,math.abs(recorded-height));
                low=math.min(low,recorded); high=math.max(high,recorded);
                index[sample.Pixel]=i;
                park.Samples[i]=sample;
            }
            int2 dx=new int2(1,0), dz=new int2(0,1);
            for(int i=0;i<park.Samples.Count;i++)
            {
                var sample=park.Samples[i]; var k=sample.Pixel;
                sample.GradePercent=-1;
                if(index.TryGetValue(k-dx,out int a) && index.TryGetValue(k+dx,out int b) &&
                    index.TryGetValue(k-dz,out int c) && index.TryGetValue(k+dz,out int d))
                {
                    float2 delta=new float2(park.Samples[b].After-park.Samples[a].After,park.Samples[d].After-park.Samples[c].After);
                    sample.GradePercent=50f*math.length(delta*scale)/terrain.scale.y;
                }
                park.Samples[i]=sample;
            }
            Mod.log.Info($"PARK_SURFACE revision={park.Header.Revision} samples={park.Samples.Count} min={low:F3} max={high:F3} maxEncodingError={maxError:F4}");
        }

        internal void CommitParkRecord(Entity site)
        {
            var park=m_PendingPark;
            if(park==null || park.Site!=site) return;
            MeasureFinishedParkSurface(park);
            CaptureParkLanes(park);
            var h=park.Header;
            h.Samples=AppendPark(site,park.Samples);
            h.Paths=AppendPark(site,park.Paths);
            h.Plan=AppendPark(site,park.Plan.Select(ch=>new LandfillParkChoice{Value=checked((byte)ch)}).ToList());
            AppendPark(site,new List<LandfillParkRevision>{h});
            m_PendingPark=null;
            Mod.log.Info($"PARK_RECORD site={site} revision={h.Revision} native={h.NativeArea:F2} finished={h.FinishedArea:F2} samples={h.Samples.y} paths={h.Paths.y} choices={h.Plan.y} spans={park.Paths.Count(p=>p.Kind==6)/4} accessPoints={park.Paths.Count(p=>p.Kind==4)} cars={park.Paths.Count(p=>p.Kind==7)/4} connections={park.Paths.Count(p=>p.Kind==8)/4} footpaths={park.Paths.Count(p=>p.Kind==9)/4}");
        }
    }

    public partial class LandfillSurfacePrototype
    {
        private Entity m_ReadParkSite;
        private int m_ReadParkRevision;
        private bool ValidParkRange<T>(Entity site,int2 range) where T:unmanaged,IBufferElementData =>
            range.x>=0 && range.y>0 && EM.HasBuffer<T>(site) &&
            range.x<=EM.GetBuffer<T>(site,true).Length-range.y;
        // Compare once per site revision. Curves may acquire new entity IDs on load.
        // Compare horizontal control points only. Connectivity does not prove routing.
        private void CheckParkConnections(Entity site, LandfillParkRevision header)
        {
            var live = new List<Game.Net.Curve>();
            var seen = new HashSet<Entity>();
            foreach (var owner in new[]{header.Area, site})
            {
                if (!EM.HasBuffer<Game.Net.SubLane>(owner)) continue;
                foreach (var link in EM.GetBuffer<Game.Net.SubLane>(owner,true))
                {
                    var e=link.m_SubLane;
                    if (!seen.Add(e) || !EM.HasComponent<Game.Net.ConnectionLane>(e) ||
                        EM.HasComponent<Game.Net.CarLane>(e) || EM.HasComponent<Game.Common.Deleted>(e) ||
                        EM.HasComponent<Game.Tools.Temp>(e) || !EM.HasComponent<Game.Net.Curve>(e)) continue;
                    live.Add(EM.GetComponentData<Game.Net.Curve>(e));
                }
            }
            var paths=EM.GetBuffer<LandfillParkPath>(site,true);
            int saved=0, matched=0, malformed=0, liveCount=live.Count;
            int end=header.Paths.x+header.Paths.y;
            for(int i=header.Paths.x;i<end;i++)
            {
                var p=paths[i];
                if(p.Kind!=8) continue;
                if(i+3>=end || paths[i+1].Kind!=8 || paths[i+2].Kind!=8 || paths[i+3].Kind!=8 ||
                    paths[i+1].Piece!=p.Piece || paths[i+2].Piece!=p.Piece || paths[i+3].Piece!=p.Piece)
                { malformed++; continue; }
                saved++;
                for(int j=live.Count-1;j>=0;j--)
                {
                    var c=live[j].m_Bezier;
                    if(math.distance(p.Point,c.a.xz)<=.05f && math.distance(paths[i+1].Point,c.b.xz)<=.05f &&
                       math.distance(paths[i+2].Point,c.c.xz)<=.05f && math.distance(paths[i+3].Point,c.d.xz)<=.05f)
                    { live.RemoveAt(j); matched++; break; }
                }
                i+=3;
            }
            Mod.log.Info($"PARK_CONNECTIONS site={site} saved={saved} live={liveCount} matchedXZ5cm={matched} malformedPoints={malformed}");
        }

        // Called only by conversion. Survey, capacity and cover billing keep their own bases.
        internal float ParkConversionArea(Entity site)
        {
            float native=ConversionArea(site);
            if(native<=0 || !EM.HasBuffer<LandfillParkRevision>(site) || !EM.HasComponent<LandfillPreparationProject>(site)) return native;
            var project=EM.GetComponentData<LandfillPreparationProject>(site);
            if(project.Phase!=PreparationPhase.Ready && project.Phase!=PreparationPhase.Committed) return native;
            var records=EM.GetBuffer<LandfillParkRevision>(site,true);
            if(records.Length==0) return native;
            var h=records[records.Length-1];
            if(h.Revision!=project.Revision || h.Area!=project.Area || h.Area!=Source(site)) return native;
            if(!ValidParkRange<LandfillParkSample>(site,h.Samples) || !ValidParkRange<LandfillParkPath>(site,h.Paths) ||
                !ValidParkRange<LandfillParkChoice>(site,h.Plan) || !math.isfinite(h.FinishedArea) ||
                h.FinishedArea<h.NativeArea) return 0;
            if(m_ReadParkSite!=site || m_ReadParkRevision!=h.Revision)
            {
                Mod.log.Info($"PARK_READ site={site} revision={h.Revision} area={h.FinishedArea:F2} samples={h.Samples.y} paths={h.Paths.y} choices={h.Plan.y}");
                m_ReadParkSite=site; m_ReadParkRevision=h.Revision;
                CheckParkConnections(site,h);
            }
            return h.FinishedArea;
        }
    }
}
