using System;
using System.Linq;
using System.Collections.Generic;
using Colossal.Mathematics;
using Colossal.Serialization.Entities;
using Game.Net;
using Game.Common;
using Game.Rendering;
using Game.Simulation;
using Game.Prefabs;
using Game.Pathfind;
using Unity.Entities;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    [InternalBufferCapacity(0)]
    public struct ParkGuardPanel:IBufferElementData,ISerializable
    {
        public Entity Lane;
        public void Serialize<T>(T w) where T:IWriter=>w.Write(Lane);
        public void Deserialize<T>(T r) where T:IReader=>r.Read(out Lane);
    }
    public struct ParkRoutePiece:IComponentData,ISerializable
    {
        public int Order;
        public void Serialize<T>(T w) where T:IWriter=>w.Write(Order);
        public void Deserialize<T>(T r) where T:IReader=>r.Read(out Order);
    }
    public struct ParkFenceChoice:IComponentData,ISerializable
    {
        public int Id;
        public void Serialize<T>(T w) where T:IWriter=>w.Write(Id);
        public void Deserialize<T>(T r) where T:IReader=>r.Read(out Id);
    }
    public struct ParkLowRail:IComponentData,ISerializable
    {
        public int Revision;
        public void Serialize<T>(T w) where T:IWriter=>w.Write(Revision);
        public void Deserialize<T>(T r) where T:IReader=>r.Read(out Revision);
    }
    public struct ParkExteriorRail:IComponentData,ISerializable
    {
        public Bezier4x3 Original;
        public void Serialize<T>(T w) where T:IWriter=>w.Write(Original);
        public void Deserialize<T>(T r) where T:IReader=>r.Read(out Original);
    }
    public partial class LandfillSurfacePrototype
    {
        // Build an independent run of short panels. Keep exact exterior curves
        // in the same direction as the wood, so style and route commute.
        private void InstallParkReturns(Entity area,Dictionary<Entity,List<(Bezier4x3 outside,Bezier4x3 top)>> plans,bool guards=false)
        {
            var occupied=new HashSet<int>();
            void Reserve(Entity e){
                if(!Live(e)||!EM.HasComponent<Game.Net.Lane>(e))return;
                var lane=EM.GetComponentData<Game.Net.Lane>(e);
                occupied.Add(lane.m_StartNode.GetLaneIndex());
                occupied.Add(lane.m_MiddleNode.GetLaneIndex());
                occupied.Add(lane.m_EndNode.GetLaneIndex());
            }
            foreach(var e in ParkRails(area))Reserve(e);
            if(EM.HasBuffer<Game.Net.SubLane>(area))
                foreach(var link in EM.GetBuffer<Game.Net.SubLane>(area,true))Reserve(link.m_SubLane);
            int node=32765;
            var created=new List<Entity>();
            var staged=new List<LandfillCornerFenceHold>();
            var replaced=new Dictionary<int,LandfillCornerFenceHold>();
            var retire=new HashSet<Entity>();
            bool hadGuards=guards && EM.HasBuffer<ParkGuardPanel>(area);
            int guardCount=hadGuards?EM.GetBuffer<ParkGuardPanel>(area,true).Length:0;
            bool had=EM.HasBuffer<LandfillCornerFenceHold>(area);
            int before=had?EM.GetBuffer<LandfillCornerFenceHold>(area,true).Length:0;
            try{
                foreach(var pair in plans){
                    var old=pair.Key;
                    var tag=EM.GetComponentData<LandfillRailStyle>(old);
                    var original=EM.GetComponentData<Curve>(old).m_Bezier;
                    var hold=new LandfillCornerFenceHold{Incoming=original,Outgoing=original};
                    var arch=EM.GetComponentData<NetLaneArchetypeData>(tag.Style).m_AreaLaneArchetype;
                    foreach(var part in pair.Value){
                        while(node>0&&(occupied.Contains(node)||occupied.Contains(node+1)||occupied.Contains(node+2)))node-=3;
                        if(node<=0)throw new InvalidOperationException("No free fence nodes. Original route kept.");
                        var lane=EM.CreateEntity(arch);
                        created.Add(lane);
                        EM.SetComponentData(lane,new PrefabRef(tag.Style));
                        EM.AddComponentData(lane,new Owner(area));
                        EM.SetComponentData(lane,EM.GetComponentData<AreaLane>(old));
                        var utility=EM.GetComponentData<Game.Net.UtilityLane>(old);
                        utility.m_Flags&=~UtilityLaneFlags.CutForTraffic;
                        EM.SetComponentData(lane,utility);
                        EM.SetComponentData(lane,new Game.Net.Lane{
                            m_StartNode=new PathNode(area,(ushort)node),m_MiddleNode=new PathNode(area,(ushort)(node+1)),
                            m_EndNode=new PathNode(area,(ushort)(node+2))});
                        node-=3;
                        EM.SetComponentData(lane,new Curve{m_Bezier=part.top,m_Length=MathUtils.Length(part.top)});
                        EM.AddComponentData(lane,tag);
                        if(!guards){
                            EM.AddComponentData(lane,new ParkRoutePiece{Order=hold.Replacements.Length});
                            EM.AddComponentData(lane,new ParkExteriorRail{Original=part.outside});
                        }
                        bool exists=EM.HasBuffer<CustomMeshColor>(lane);
                        int state=!exists?1:EM.IsComponentEnabled<CustomMeshColor>(lane)?2:3;
                        var colors=exists?EM.GetBuffer<CustomMeshColor>(lane):EM.AddBuffer<CustomMeshColor>(lane);
                        colors.Clear();colors.Add(WoodTint());
                        EM.SetComponentEnabled<CustomMeshColor>(lane,true);
                        EM.AddComponentData(lane,new LandfillWoodFacing{ColorState=10+state});
                        EM.AddComponent<Created>(lane);EM.AddComponent<Updated>(lane);EM.AddComponent<BatchesUpdated>(lane);
                        if(!guards)hold.Replacements.Add(lane);
                    }
                    staged.Add(hold);
                }
                if(guards){
                    var saved=EM.HasBuffer<ParkGuardPanel>(area)?EM.GetBuffer<ParkGuardPanel>(area):EM.AddBuffer<ParkGuardPanel>(area);
                    saved.EnsureCapacity(saved.Length+created.Count);
                    foreach(var lane in created)saved.Add(new ParkGuardPanel{Lane=lane});
                    return;
                }
                var buffer=had?EM.GetBuffer<LandfillCornerFenceHold>(area):EM.AddBuffer<LandfillCornerFenceHold>(area);
                int pos=0;
                foreach(var key in plans.Keys){
                    var hold=staged[pos++];
                    int existing=-1;
                    for(int i=0;i<before;i++){
                        var ids=buffer[i].Replacements;
                        if(ids.Length>0&&ids[0]==key){existing=i;break;}
                    }
                    if(existing<0){buffer.Add(hold);retire.Add(key);continue;}
                    var prior=buffer[existing];
                    replaced.Add(existing,prior);
                    hold.Incoming=prior.Incoming;hold.Outgoing=prior.Outgoing;
                    foreach(var lane in prior.Replacements)retire.Add(lane);
                    buffer[existing]=hold;
                }
                foreach(var old in retire){EM.AddComponent<BatchesUpdated>(old);EM.AddComponent<Deleted>(old);}
            }catch{
                if(guards){
                    if(hadGuards)EM.GetBuffer<ParkGuardPanel>(area).ResizeUninitialized(guardCount);
                    else if(EM.HasBuffer<ParkGuardPanel>(area))EM.RemoveComponent<ParkGuardPanel>(area);
                    foreach(var lane in created)if(EM.Exists(lane))EM.AddComponent<Deleted>(lane);
                    throw;
                }
                foreach(var old in retire)if(EM.HasComponent<Deleted>(old))EM.RemoveComponent<Deleted>(old);
                if(replaced.Count>0){
                    var buffer=EM.GetBuffer<LandfillCornerFenceHold>(area);
                    foreach(var pair in replaced)buffer[pair.Key]=pair.Value;
                }
                if(had)EM.GetBuffer<LandfillCornerFenceHold>(area).ResizeUninitialized(before);
                else if(EM.HasBuffer<LandfillCornerFenceHold>(area))EM.RemoveComponent<LandfillCornerFenceHold>(area);
                foreach(var lane in created)EM.AddComponent<Deleted>(lane);
                throw;
            }
        }
        // Keep actual post coordinates and saved exterior curves. Only adjust
        // the repeat length on standalone, decorative park panels. A fractional
        // last repeat can clip the rails while leaving the vertical pickets.
        private void FitParkPanels(Entity area,Entity style,HashSet<Entity> selected=null)
        {
            if(!EM.HasBuffer<Game.Prefabs.SubMesh>(style))return;
            float pitch=0;
            foreach(var sub in EM.GetBuffer<Game.Prefabs.SubMesh>(style,true)){
                if(!EM.HasComponent<Game.Prefabs.MeshData>(sub.m_SubMesh))continue;
                var mesh=EM.GetComponentData<Game.Prefabs.MeshData>(sub.m_SubMesh);
                float width=MathUtils.Size(mesh.m_Bounds).z;
                if(mesh.m_TilingCount>0 && width>0)
                    pitch=math.max(pitch,math.max(1f,width)/mesh.m_TilingCount);
            }
            var ground=m_Terrain.GetHeightData(waitForPending:true);
            var ends=new Dictionary<int2,int>();
            void Post(float3 p){
                var key=(int2)math.round(p.xz*10f);
                ends.TryGetValue(key,out int count);
                ends[key]=count+1;
            }
            int fitted=0,buried=0;float deepest=0;
            float3 worst=default;
            foreach(var lane in selected??ParkRails(area)){
                if(!Live(lane)||!EM.HasComponent<LandfillRailStyle>(lane)||!EM.HasComponent<Curve>(lane)||
                    EM.HasComponent<Overridden>(lane)||EM.HasComponent<Game.Objects.Attached>(lane)||
                    !EM.HasComponent<PrefabRef>(lane)||EM.GetComponentData<PrefabRef>(lane).m_Prefab!=style||
                    (EM.HasBuffer<CutRange>(lane)&&EM.GetBuffer<CutRange>(lane,true).Length!=0))continue;
                var curve=EM.GetComponentData<Curve>(lane);
                float length=MathUtils.Length(curve.m_Bezier);
                Post(curve.m_Bezier.a);Post(curve.m_Bezier.d);
                if(ground.isCreated){
                    int n=math.clamp((int)math.ceil(length/2),2,512);
                    float depth=0;
                    for(int k=0;k<=n;k++){
                        var p=MathUtils.Position(curve.m_Bezier,k/(float)n);
                        depth=math.max(depth,TerrainUtils.SampleHeight(ref ground,p)-p.y);
                        if(depth>deepest){deepest=depth;worst=p;}
                    }
                    if(depth>.35f)buried++;
                }
                // Round up partial panels so the mesh reaches the next fixed post.
                // Never shorten a span or extend its actual Bezier beyond the post.
                if(length<.01f || pitch<=.01f)continue;
                float repeat=math.ceil((length-.001f)/pitch)*pitch;
                curve.m_Length=math.max(length,repeat);
                EM.SetComponentData(lane,curve);
                EM.AddComponent<BatchesUpdated>(lane);
                fitted++;
            }
            Mod.log.Info($"PARK_PANEL style={style} pitch={pitch:F3} checked={fitted} buried={buried} maxDepth={deepest:F2} at={worst}");
            Mod.log.Info("PARK_OPEN_ENDS decimeters="+string.Join(" ",ends.Where(p=>p.Value==1).Take(40).Select(p=>p.Key.ToString())));
        }
        private void SeatExteriorPanels(Entity area,List<Entity> candidates)
        {
            var ground=m_Terrain.GetHeightData(waitForPending:true);
            if(!ground.isCreated)return;
            var held=new HashSet<Entity>();
            if(EM.HasBuffer<LandfillCornerFenceHold>(area))
                foreach(var hold in EM.GetBuffer<LandfillCornerFenceHold>(area,true))
                    foreach(var id in hold.Replacements.ToArray())held.Add(id);
            var split=new Dictionary<Entity,List<(Bezier4x3 outside,Bezier4x3 top)>>();
            foreach(var lane in candidates){
                if(!Live(lane)||held.Contains(lane)||EM.HasComponent<ParkExteriorRail>(lane)||
                    EM.HasComponent<Game.Objects.Attached>(lane)||EM.HasComponent<Overridden>(lane)||
                    !EM.HasComponent<Owner>(lane)||EM.GetComponentData<Owner>(lane).m_Owner!=area||
                    !EM.HasComponent<AreaLane>(lane)||!EM.HasComponent<Game.Net.UtilityLane>(lane)||
                    EM.HasComponent<Game.Net.ConnectionLane>(lane)||!EM.HasComponent<Curve>(lane)||
                    (EM.HasBuffer<CutRange>(lane)&&EM.GetBuffer<CutRange>(lane,true).Length>0))continue;
                var b=EM.GetComponentData<Curve>(lane).m_Bezier;
                int count=(int)math.round(MathUtils.Length(b)/5f);
                if(count<2||count>new LandfillCornerFenceHold().Replacements.Capacity)continue;
                float3 Seat(float3 p)=>new float3(p.x,TerrainUtils.SampleHeight(ref ground,p),p.z);
                bool adjust=false;
                for(int j=1;j<count*4;j++){
                    var p=MathUtils.Position(b,j/(float)(count*4));
                    if(math.abs(Seat(p).y-p.y)>.22f){adjust=true;break;}
                }
                if(!adjust)continue;
                var panels=new List<(Bezier4x3,Bezier4x3)>();
                float3 last=b.a;
                for(int j=0;j<count;j++){
                    var part=MathUtils.Cut(b,new Bounds1(j/(float)count,(j+1f)/count));
                    var d=j==count-1?b.d:Seat(part.d);
                    var panel=new Bezier4x3(last,Seat(part.b),Seat(part.c),d);
                    panels.Add((panel,panel));
                    last=d;
                }
                split.Add(lane,panels);
            }
            if(split.Count>0)InstallParkReturns(area,split);
            Mod.log.Info($"PARK_EXTERIOR_SEATED runs={split.Count}");
        }
        private void RestoreParkRail(Entity lane)
        {
            if(!EM.HasComponent<ParkExteriorRail>(lane))return;
            var b=EM.GetComponentData<ParkExteriorRail>(lane).Original;
            EM.SetComponentData(lane,new Curve{m_Bezier=b,m_Length=MathUtils.Length(b)});
            EM.RemoveComponent<ParkExteriorRail>(lane);
            EM.AddComponent<Updated>(lane);
            EM.AddComponent<BatchesUpdated>(lane);
        }

        private string RemoveGuardPanels(Entity area)
        {
            if(!EM.HasBuffer<ParkGuardPanel>(area))return "No supplemental crest sections.";
            var ids=EM.GetBuffer<ParkGuardPanel>(area,true).AsNativeArray().ToArray();
            int count=0;
            {
                foreach(var entry in ids){
                    var lane=entry.Lane;
                    if(!Live(lane)||!EM.HasComponent<Owner>(lane)||EM.GetComponentData<Owner>(lane).m_Owner!=area)continue;
                    EM.AddComponent<BatchesUpdated>(lane);
                    EM.AddComponent<Deleted>(lane);
                    count++;
                }
            }
            EM.RemoveComponent<ParkGuardPanel>(area);
            return $"Removed {count} supplemental spans. Main route unchanged.";
        }

        // March the upper boundary of steep ground, independently of the
        // perimeter. Sample the actual downhill grade, not rail direction.
        // Both fence tools use these exact terrain contour segments. Only
        // transition ramps depart from the crest on an eligible bank.
        private static List<(float2 start,float2 end,float2 down,bool steep)> BankContour(
            HashSet<int2> free,Func<int2,float2> WorldAt,Func<float2,float> Y)
        {
            var segments=new List<(float2,float2,float2,bool)>();
            var grades=new Dictionary<int2,float>();
            var origin=WorldAt(new int2(0,0));
            var spacing=WorldAt(new int2(1,1))-origin;
            var x=new float2(2,0);var z=new float2(0,2);
            float2 Down(float2 p)=>new float2(Y(p-x)-Y(p+x),Y(p-z)-Y(p+z))*.25f;
            foreach(var px in free)grades[px]=math.length(Down(WorldAt(px)))-1f/3f;
            var corners=new[]{new int2(0,0),new int2(1,0),new int2(1,1),new int2(0,1)};
            var hits=new float2[4];
            foreach(var px in free){
                int count=0;
                for(int k=0;k<4;k++){
                    var a=px+corners[k];var b=px+corners[(k+1)%4];
                    if(!grades.TryGetValue(a,out float u)||!grades.TryGetValue(b,out float v)){count=0;break;}
                    if((u>=0)!=(v>=0))hits[count++]=math.lerp(WorldAt(a),WorldAt(b),u/(u-v));
                }
                if(count!=2)continue;
                var start=hits[0];var end=hits[1];var mid=(start+end)*.5f;
                var down=math.normalizesafe(Down(mid));
                // Reject the toe and any local undulation below one metre of drop.
                float fall=Y(mid)-Y(mid+4*down);
                float below=math.length(Down(mid+2*down)),above=math.length(Down(mid-2*down));
                bool steep=fall>=1 && below>=1f/3f && above<1f/3f;
                // Keep borderline samples only as links between confirmed banks.
                if(!steep && (fall<.65f || below<.22f || above>below+.04f))continue;
                // The trigger marks a hazard, not the top of the bank. Use
                // the same terrain-derived post for both adjacent segments.
                float2 CrestPost(float2 p){
                    var uphill=-math.normalizesafe(Down(p));
                    var result=p;
                    for(int k=1;k<=8;k++){
                        var next=p+uphill*(k*.5f);
                        if(!free.Contains((int2)math.round((next-origin)/spacing))||Y(next)<Y(result)-.01f)break;
                        result=next;
                        if(math.dot(Down(next),-uphill)<=.07f)break;
                    }
                    return result;
                }
                var first=CrestPost(start);var last=CrestPost(end);
                if(math.distance(first,last)>.05f)segments.Add((first,last,down,steep));
            }
            return segments;
        }
        private string AddGuardPanels(Entity site,Entity area,ParkHeightmap map,Entity[] lanes)
        {
            var grid=m_Terrain.GetHeightData(waitForPending:true);
            var h=map.Header;
            if(!grid.isCreated||math.any(grid.scale!=h.Scale)||math.any(grid.offset!=h.Offset))return "Terrain grid changed.";
            var seed=lanes.FirstOrDefault(l=>EM.HasComponent<AreaLane>(l)&&EM.HasComponent<Game.Net.UtilityLane>(l)&&
                !EM.HasComponent<Game.Objects.Attached>(l)&&!EM.HasComponent<Overridden>(l));
            if(seed==Entity.Null)return "No suitable fence template.";
            if(!ValidParkRange<LandfillParkPath>(site,h.Paths))return "Missing recorded site boundary. No fences added.";
            var paths=EM.GetBuffer<LandfillParkPath>(site,true);
            var loops=new Dictionary<(int kind,int piece),List<float2>>();
            for(int i=h.Paths.x;i<h.Paths.x+h.Paths.y;i++){
                var path=paths[i];
                if(path.Kind<0||path.Kind>2)continue;
                var key=((int)path.Kind,(int)path.Piece);
                if(!loops.TryGetValue(key,out var loop))loops[key]=loop=new List<float2>();
                loop.Add(path.Point);
            }
            if(!loops.TryGetValue((0,0),out var footprint)||footprint.Count<3)return "Missing site outline. No fences added.";
            bool InsideFinishedSite(float2 p){
                foreach(var loop in loops.Values){
                    bool inside=false;
                    for(int i=0,j=loop.Count-1;i<loop.Count;j=i++){
                        var a=loop[i];var b=loop[j];
                        if((a.y>p.y)!=(b.y>p.y) && p.x<(b.x-a.x)*(p.y-a.y)/(b.y-a.y)+a.x)inside=!inside;
                    }
                    if(inside)return true;
                }
                return false;
            }
            var free=new HashSet<int2>(map.Levels.Where(p=>(p.Block & ~LandfillPreparationSystem.ParkOwnBorderMask)==0).Select(p=>p.Pixel));
            float2 WorldAt(int2 p)=>(float2)p/grid.scale.xz-grid.offset.xz;
            int2 Pixel(float2 p)=>(int2)math.round((p+grid.offset.xz)*grid.scale.xz);
            float Y(float2 p)=>TerrainUtils.SampleHeight(ref grid,new float3(p.x,0,p.y));
            float3 Post(float2 p)=>new float3(p.x,Y(p),p.y);
            var occupied=new HashSet<int2>();
            // Exclude the strip between the original boundary and the active
            // crest route. An exterior fence at the toe must not suppress a guard.
            var swept=new List<(float2 a,float2 b,float2 c,float2 min,float2 max)>();
            var upperRuns=new List<(float2 a,float2 b,float2 tangent)>();
            bool MainCovers(float2 p,float2 down){
                // Compare station along the bank. A nearby ramp crossing
                // perpendicular to it is not a longitudinal guard.
                var tangent=new float2(-down.y,down.x);
                foreach(var rail in upperRuns){
                    if(math.abs(math.dot(tangent,rail.tangent))<.70f)continue;
                    float extent=math.dot(rail.b-rail.a,tangent);
                    if(math.abs(extent)<.01f)continue;
                    float t=math.dot(p-rail.a,tangent)/extent;
                    if(t<0 || t>1)continue;
                    var hit=math.lerp(rail.a,rail.b,t);
                    float offset=math.dot(p-hit,down);
                    if(offset< -3 || Y(hit)<Y(p)-.55f)continue;
                    if(offset>3 && Y(hit+down*4)>Y(hit-down*4)+.25f)continue;
                    // Stop at a different bank or a valley. Never let the far
                    // side of the landfill count as protection for this crest.
                    bool same=true;
                    for(float d=2;d<offset;d+=2){
                        var q=p-down*d;
                        if(!free.Contains(Pixel(q)) || Y(q)<Y(p)-.5f || Y(q)>Y(hit)+.75f){same=false;break;}
                    }
                    if(same)return true;
                }
                return false;
            }
            float Cross(float2 a,float2 b)=>a.x*b.y-a.y*b.x;
            void Triangle(float2 a,float2 b,float2 c){
                if(math.abs(Cross(b-a,c-a))<.001f)return;
                swept.Add((a,b,c,math.min(a,math.min(b,c)),math.max(a,math.max(b,c))));
            }
            bool OutsideRoute(float2 p){
                foreach(var t in swept){
                    if(math.any(p<t.min)||math.any(p>t.max))continue;
                    float u=Cross(t.b-t.a,p-t.a),v=Cross(t.c-t.b,p-t.b),w=Cross(t.a-t.c,p-t.c);
                    if((u>=0 && v>=0 && w>=0)||(u<=0 && v<=0 && w<=0))return true;
                }
                return false;
            }
            foreach(var lane in lanes){
                var b=EM.GetComponentData<Curve>(lane).m_Bezier;
                int n=math.max(1,(int)math.ceil(MathUtils.Length(b)*2));
                int pieces=math.max(1,(int)math.ceil(MathUtils.Length(b)/3));
                for(int k=0;k<pieces;k++){
                    var a=MathUtils.Position(b,k/(float)pieces).xz;
                    var end=MathUtils.Position(b,(k+1f)/pieces).xz;
                    upperRuns.Add((a,end,math.normalizesafe(end-a)));
                }
                if(EM.HasComponent<ParkExteriorRail>(lane)){
                    var old=EM.GetComponentData<ParkExteriorRail>(lane).Original;
                    Triangle(old.a.xz,old.d.xz,b.d.xz);
                    Triangle(old.a.xz,b.d.xz,b.a.xz);
                }
                for(int i=0;i<=n;i++)occupied.Add((int2)math.round(MathUtils.Position(b,i/(float)n).xz));
            }
            bool Clear(float2 p){
                if(!free.Contains(Pixel(p))||!InsideFinishedSite(p)||OutsideRoute(p))return false;
                var q=(int2)math.round(p);
                for(int i=-2;i<=2;i++)for(int j=-2;j<=2;j++)
                    if(i*i+j*j<=5&&occupied.Contains(q+new int2(i,j)))return false;
                return true;
            }
            var plans=new List<(Bezier4x3 outside,Bezier4x3 top)>();
            var links=new Dictionary<int2,List<int>>();
            var strong=new HashSet<int>();
            int2 Endpoint(float3 p)=>(int2)math.round(p.xz*100);
            void Link(float3 p,int index){
                var key=Endpoint(p);
                if(!links.TryGetValue(key,out var items))links[key]=items=new List<int>();
                items.Add(index);
            }
            foreach(var segment in BankContour(free,WorldAt,Y)){
                var (start,end,down,steep)=segment;
                var mid=(start+end)*.5f;
                if(MainCovers(start,down)||MainCovers(mid,down)||MainCovers(end,down))continue;
                bool guarded=false;
                for(int j=1;j<=16;j++){
                    var uphill=mid-down*j;
                    if(!free.Contains(Pixel(uphill))||Y(uphill)<Y(mid)-.5f)break;
                    var q=(int2)math.round(uphill);
                    if(occupied.Contains(q)||occupied.Contains(q+new int2(1,0))||
                       occupied.Contains(q-new int2(1,0))||occupied.Contains(q+new int2(0,1))||
                       occupied.Contains(q-new int2(0,1))){guarded=true;break;}
                }
                if(guarded)continue;
                if(math.dot(end-start,new float2(-down.y,down.x))<0)(start,end)=(end,start);
                var line=new Bezier4x3(Post(start),Post(math.lerp(start,end,1f/3)),Post(math.lerp(start,end,2f/3)),Post(end));
                bool ok=true;
                int checks=math.max(8,(int)math.ceil(MathUtils.Length(line)*4));
                for(int j=0;j<=checks;j++){
                    var p=MathUtils.Position(line,j/(float)checks);
                    if(!Clear(p.xz)||math.abs(Y(p.xz)-p.y)>.25f){ok=false;break;}
                }
                if(!ok)continue;
                if(steep)strong.Add(plans.Count);
                Link(line.a,plans.Count);Link(line.d,plans.Count);
                plans.Add((line,line));
            }
            // Bridge at most two marginal contour cells. No crossing excluded cells.
            var keep=new HashSet<int>(strong);
            foreach(int i in strong){
                int current=i;
                var path=new List<int>();
                for(int k=0;k<3;k++){
                    var joint=links[Endpoint(plans[current].top.d)];
                    if(joint.Count!=2)break;
                    int next=joint[0]==current?joint[1]:joint[0];
                    if(next==i || !Endpoint(plans[next].top.a).Equals(Endpoint(plans[current].top.d)))break;
                    if(strong.Contains(next)){keep.UnionWith(path);break;}
                    path.Add(next);current=next;
                }
            }
            var seen=new HashSet<int>();
            foreach(int i in keep.ToArray()){
                if(!seen.Add(i))continue;
                var run=new List<int>{i};float length=0;
                for(int j=0;j<run.Count;j++){
                    var b=plans[run[j]].top;length+=MathUtils.Length(b);
                    foreach(var end in new[]{Endpoint(b.a),Endpoint(b.d)})
                        foreach(var index in links[end])if(keep.Contains(index)&&seen.Add(index))run.Add(index);
                }
                if(length<6)keep.ExceptWith(run);
            }
            // Close approaching ends against the actual upper rail. Only the
            // final tie-in can enter the normal parallel-fence clearance.
            var ties=new List<(Bezier4x3 outside,Bezier4x3 top)>();
            var rails=lanes
                .Select(l=>EM.GetComponentData<Curve>(l).m_Bezier).ToArray();
            // Pair facing ends of the same bank before connecting to a primary
            // rail. Never span unknown, access, occupied or excluded ground.
            var paired=new HashSet<int2>();
            // At a saddle the two open ends may have opposite winding.
            var tips=new List<(float3 end,float3 back,int index)>();
            foreach(int index in keep){
                var line=plans[index].top;
                if(links[Endpoint(line.a)].Count(keep.Contains)==1)tips.Add((line.a,line.d,index));
                if(links[Endpoint(line.d)].Count(keep.Contains)==1)tips.Add((line.d,line.a,index));
            }
            // Weld adjacent samples split by terrain quantization. Do not
            // create extra tiny lanes that the wood mesh cannot render.
            foreach(var a in tips)foreach(var b in tips){
                if(a.index>=b.index||paired.Contains(Endpoint(a.end))||paired.Contains(Endpoint(b.end))||
                   math.distance(a.end,b.end)>.12f)continue;
                var line=plans[b.index].top;
                if(Endpoint(line.a).Equals(Endpoint(b.end)))line.a=a.end;else line.d=a.end;
                plans[b.index]=(line,line);
                paired.Add(Endpoint(a.end));paired.Add(Endpoint(b.end));
            }
            foreach(var tip in tips){
                var from=(d:tip.end,a:tip.back);
                if(paired.Contains(Endpoint(from.d)))continue;
                var direction=math.normalizesafe(from.d.xz-from.a.xz);
                foreach(var other in tips.OrderBy(b=>math.distancesq(b.end.xz,from.d.xz))){
                    if(other.index==tip.index)continue;
                    var to=(a:other.end,d:other.back);
                    float gap=math.distance(to.a.xz,from.d.xz);
                    if(gap>26)break;
                    if(gap<.3f||paired.Contains(Endpoint(to.a))||math.abs(to.a.y-from.d.y)>.35f*gap)continue;
                    var axis=(to.a.xz-from.d.xz)/gap;
                    if(math.dot(axis,direction)<-.5f||math.dot(axis,math.normalizesafe(to.d.xz-to.a.xz))<-.5f)continue;
                    var down=new float2(axis.y,-axis.x);
                    var midGap=(to.a.xz+from.d.xz)*.5f;
                    if(Y(midGap+down*4)>Y(midGap-down*4))down=-down;
                    // Try a shallow dogleg along the upper shelf if the chord
                    // runs through the bank. Require clear ground all the way.
                    var bestBridge=new List<Bezier4x3>();
                    float bestCost=float.PositiveInfinity;
                    foreach(float skew in new[]{0f,-.65f,.65f})
                    foreach(float offset in new[]{0f,-1f,1f,-2f,2f,-3f,3f,-4f,4f,-5f,5f,-6f,6f,-8f,8f}){
                        if(math.abs(offset)>gap*.52f)continue;
                        var bridge=new List<Bezier4x3>();
                        int count=math.max(1,(int)math.ceil(gap/2));
                        float peak=0;
                        var start=from.d;
                        for(int i=1;i<=count;i++){
                            float u=i/(float)count;
                            var end=i==count?to.a:Post(math.lerp(from.d.xz,to.a.xz,u)+down*(4*u*(1-u)*offset*(1+skew*(2*u-1))));
                            var line=new Bezier4x3(start,Post(math.lerp(start.xz,end.xz,1f/3)),
                                Post(math.lerp(start.xz,end.xz,2f/3)),end);
                            int samples=(int)math.ceil(math.distance(start.xz,end.xz)*4);
                            bool valid=true;
                            float prev=start.y;
                            for(int k=0;k<=samples;k++){
                                var point=MathUtils.Position(line,k/(float)samples);
                                var q=point.xz;
                                var z=Y(q);
                                peak=math.max(peak,math.abs(z-prev)*samples/math.distance(start.xz,end.xz));
                                prev=z;
                                if(!Clear(q)||math.abs(z-point.y)>.25f||peak>.35f||
                                   z<math.min(from.d.y,to.a.y)-.45f||z>math.max(from.d.y,to.a.y)+.65f){valid=false;break;}
                            }
                            if(!valid)break;
                            bridge.Add(line);start=end;
                        }
                        float cost=math.max(.07f,peak)+math.abs(offset)*.01f;
                        if(bridge.Count==count&&cost<bestCost){bestCost=cost;bestBridge=bridge;}
                    }
                    if(bestBridge.Count==0)continue;
                    foreach(var line in bestBridge)ties.Add((line,line));
                    paired.Add(Endpoint(from.d));paired.Add(Endpoint(to.a));
                    break;
                }
            }
            Mod.log.Info($"PARK_GUARD_BRIDGES pairs={paired.Count/2}");
            void Attach(float3 tip,float3 behind,bool reverse){
                if(paired.Contains(Endpoint(tip)))return;
                if(links[Endpoint(tip)].Count(keep.Contains)!=1)return;
                var forward=math.normalizesafe(tip.xz-behind.xz);
                var candidates=new List<(float cost,float3 point)>();
                foreach(var rail in rails){
                    int count=math.max(2,(int)math.ceil(MathUtils.Length(rail)*2));
                    for(int k=0;k<=count;k++){
                        var target=MathUtils.Position(rail,k/(float)count);
                        var v=target.xz-tip.xz;
                        float span=math.length(v);
                        if(span>18||span<.3f||math.dot(forward,v)<-.05f*span||
                            math.abs(target.y-tip.y)>.35f*span||math.abs(target.y-Y(target.xz))>.25f)continue;
                        candidates.Add((span+12*math.max(0,math.abs(target.y-tip.y)/span-.07f),target));
                    }
                }
                foreach(var candidate in candidates.OrderBy(t=>t.cost)){
                    var hit=candidate.point;
                    float distance=math.distance(hit.xz,tip.xz);
                    int count=math.max(1,(int)math.ceil(distance/4));
                    var joins=new List<Bezier4x3>();
                    var start=tip;
                    for(int i=1;i<=count;i++){
                        var end=i==count?hit:Post(math.lerp(tip.xz,hit.xz,i/(float)count));
                        var join=new Bezier4x3(start,Post(math.lerp(start.xz,end.xz,1f/3)),Post(math.lerp(start.xz,end.xz,2f/3)),end);
                        int steps=(int)math.ceil(distance*4/count);
                        bool valid=true;
                        for(int step=1;step<=steps;step++){
                            if(step==steps&&i==count)break;
                            var q=MathUtils.Position(join,step/(float)steps);
                            if(!free.Contains(Pixel(q.xz))||!InsideFinishedSite(q.xz)||OutsideRoute(q.xz)||
                               math.abs(Y(q.xz)-q.y)>.25f||q.y<math.min(tip.y,hit.y)-.35f||
                               (math.distance(q.xz,hit.xz)>3&&!Clear(q.xz))){valid=false;break;}
                        }
                        if(!valid)break;
                        joins.Add(reverse?new Bezier4x3(join.d,join.c,join.b,join.a):join);
                        start=end;
                    }
                    if(joins.Count!=count)continue;
                    foreach(var join in joins)ties.Add((join,join));
                    paired.Add(Endpoint(tip));
                    return;
                }
            }
            foreach(int i in keep){
                var segment=plans[i].top;
                Attach(segment.a,segment.d,true);Attach(segment.d,segment.a,false);
            }
            foreach(var tip in tips)if(!paired.Contains(Endpoint(tip.end))){
                float nearest=rails.Min(r=>math.min(math.distance(r.a.xz,tip.end.xz),math.distance(r.d.xz,tip.end.xz)));
                Mod.log.Info($"PARK_GUARD_FREE tip={tip.end} nearestMainPost={nearest:F2}");
            }
            plans=plans.Where((part,index)=>keep.Contains(index)).ToList();
            plans.AddRange(ties);
            Mod.log.Info($"PARK_GUARD_JOINS attached={ties.Count}");
            if(plans.Count==0)return "No additional clear crest spans found at 1:3 and 1 m drop.";
            if(plans.Count>9000)return "Too many spans for the available fence nodes. No change made.";
            InstallParkReturns(area,new Dictionary<Entity,List<(Bezier4x3 outside,Bezier4x3 top)>>{{seed,plans}},true);
            FitParkPanels(area,EM.GetComponentData<PrefabRef>(seed).m_Prefab);
            Mod.log.Info($"PARK_GUARD area={area} added={plans.Count} preserved={lanes.Length}");
            return $"Added {plans.Count} crest spans. Existing fences kept. Inspect gaps near obstacles.";
        }

        private void ClipLateRail(Entity lane,bool hide)
        {
            if(hide){
                EM.AddComponent<Overridden>(lane);
                var cuts=EM.HasBuffer<CutRange>(lane)?EM.GetBuffer<CutRange>(lane):EM.AddBuffer<CutRange>(lane);
                cuts.Add(new CutRange{m_CurveDelta=new Bounds1(0f,1f)});
            }else{
                if(EM.HasBuffer<CutRange>(lane)){
                    var cuts=EM.GetBuffer<CutRange>(lane);
                    if(cuts.Length>0&&cuts[cuts.Length-1].m_CurveDelta.min==0f&&cuts[cuts.Length-1].m_CurveDelta.max==1f)
                        cuts.RemoveAt(cuts.Length-1);
                }
                EM.RemoveComponent<Overridden>(lane);
            }
            EM.AddComponent<Updated>(lane);
        }

        internal string ParkRailTool(Entity site,ParkHeightmap map,int mode)
        {
            var h=map.Header;
            var area=h.Area;
            var lanes=ParkRails(area).Where(l=>Live(l)&&EM.HasComponent<LandfillRailStyle>(l)&&
                EM.HasComponent<Owner>(l)&&EM.GetComponentData<Owner>(l).m_Owner==area&&
                EM.HasComponent<Curve>(l)&&!EM.HasComponent<Game.Net.ConnectionLane>(l)&&
                !EM.HasComponent<Game.Tools.Temp>(l)).ToArray();
            if(lanes.Length==0)return "No closed perimeter fence found.";
            if(mode==11)return RemoveGuardPanels(area);
            if(mode==10)return AddGuardPanels(site,area,map,lanes);
            if(mode>=8){
                bool low=mode==8;
                var style=ResolveParkFence(mode);
                if(style==Entity.Null)return "The requested residential fence is unavailable in this playset.";
                SetClosureRail(area,style);
                FitParkPanels(area,style);
                int matches=lanes.Count(l=>EM.GetComponentData<PrefabRef>(l).m_Prefab==style);
                if(matches!=lanes.Length)return $"Only {matches} of {lanes.Length} spans matched the selected style. Check the perimeter.";
                if(low&&!EM.HasComponent<ParkLowRail>(area))EM.AddComponentData(area,new ParkLowRail{Revision=h.Revision});
                if(!low&&EM.HasComponent<ParkLowRail>(area))EM.RemoveComponent<ParkLowRail>(area);
                var choice=new ParkFenceChoice{Id=mode};
                if(EM.HasComponent<ParkFenceChoice>(area))EM.SetComponentData(area,choice);
                else EM.AddComponentData(area,choice);
                return $"Updated {matches} spans. Route unchanged.";
            }
            if(EM.HasBuffer<ParkGuardPanel>(area) && EM.GetBuffer<ParkGuardPanel>(area,true).Length>0)
                return "Remove supplemental crest sections before changing the main route. Add them again after routing.";
            if(mode==7){
                int count=0;
                foreach(var lane in lanes)if(EM.HasComponent<ParkExteriorRail>(lane)){RestoreParkRail(lane);count++;}
                FitParkPanels(area,EM.GetComponentData<PrefabRef>(lanes[0]).m_Prefab);
                return $"Restored {count} exterior spans.";
            }
            if(!ValidParkRange<LandfillParkPath>(site,h.Paths)||!ValidParkRange<LandfillParkChoice>(site,h.Plan))
                return "Missing recorded perimeter or grading choices.";
            var ring=new List<float2>();
            var paths=EM.GetBuffer<LandfillParkPath>(site,true);
            for(int i=h.Paths.x;i<h.Paths.x+h.Paths.y;i++)if(paths[i].Kind==0)ring.Add(paths[i].Point);
            var bytes=EM.GetBuffer<LandfillParkChoice>(site,true);
            var text=new System.Text.StringBuilder();
            for(int i=h.Plan.x;i<h.Plan.x+h.Plan.y;i++)text.Append((char)bytes[i].Value);
            var fields=text.ToString().Split('|','~')[0].Split(':');
            var codes=fields.Last().Split(',');
            if(ring.Count<3||fields.Length!=2||codes.Length!=3*ring.Count)return "Cannot identify the original edge types.";
            float winding=0;
            for(int i=0;i<ring.Count;i++){
                var a=ring[i];var b=ring[(i+1)%ring.Count];
                winding+=a.x*b.y-a.y*b.x;
            }
            var grid=m_Terrain.GetHeightData(waitForPending:true);
            if(!grid.isCreated||math.any(grid.scale!=h.Scale)||math.any(grid.offset!=h.Offset))return "Terrain grid changed.";
            // An edge with a grouped inward design has only one encoded owner.
            // The zeroes for subsequent short segments do not mean As-is.
            int nEdges=ring.Count;
            bool Bend(int i,int j){
                var u=ring[(i+1)%nEdges]-ring[i];var v=ring[(j+1)%nEdges]-ring[j];
                return math.max(math.length(u),math.length(v))<=16f &&
                    math.dot(math.normalizesafe(u),math.normalizesafe(v))>=.7660444f;
            }
            var crest=new bool[nEdges];
            for(int i=0;i<nEdges;i++){
                int head=i;
                for(int k=1;k<nEdges;k++){
                    int prev=(head+nEdges-1)%nEdges;
                    if(!Bend(prev,head))break;
                    head=prev;
                }
                crest[i]=(codes[i*3]=="0"||codes[i*3]=="1") &&
                    (codes[head*3]=="0"||codes[head*3]=="1");
            }
            // Movement across the site's own fence is allowed. Keep every other
            // restriction, especially access links, buildings and external fences.
            var allowed=new HashSet<int2>(map.Levels.Where(p=>(p.Block & ~LandfillPreparationSystem.ParkOwnBorderMask)==0).Select(p=>p.Pixel));
            float Height(float2 p)=>TerrainUtils.SampleHeight(ref grid,new float3(p.x,0,p.y));
            var contour=BankContour(allowed,p=>(float2)p/grid.scale.xz-grid.offset.xz,Height);
            int crestHits=0;
            int blocked=0,noRise=0;
            float3 Move(float3 original,float2 tangent){
                var p=original.xz;
                for(int i=0;i<ring.Count;i++){
                    if(!crest[i])continue;
                    var a=ring[i];var d=ring[(i+1)%ring.Count]-a;
                    float length=math.length(d);
                    if(length<4)continue;
                    d/=length;
                    if(math.abs(math.dot(tangent,d))<.97f)continue;
                    float along=math.dot(p-a,d);
                    if(along<1||along>length-1||math.distance(a+d*along,p)>1.5f)continue;
                    var n=new float2(-d.y,d.x)*math.sign(winding);
                    float start=Height(p),best=float.PositiveInfinity;
                    foreach(var segment in contour){
                        if(!segment.steep || math.dot(segment.down,n)>-.45f)continue;
                        var span=segment.end-segment.start;
                        float denom=math.dot(span,d);
                        if(math.abs(denom)<1e-5f)continue;
                        float t=math.dot(p-segment.start,d)/denom;
                        if(t<0||t>1)continue;
                        float reach=math.dot(segment.start+span*t-p,n);
                        if(reach<1 || reach>=best || Height(p+n*reach)<start+1)continue;
                        best=reach;
                    }
                    if(math.isfinite(best)){
                        for(float j=3;j<best;j+=.5f){
                            if(!allowed.Contains((int2)math.round((p+n*j+h.Offset.xz)*h.Scale.xz))){blocked++;return original;}
                        }
                        var lip=p+n*best;
                        crestHits++;
                        return new float3(lip.x,Height(lip),lip.y);
                    }
                    noRise++;
                    break;
                }
                return original;
            }
            // Only reroute original boundary lanes. Exterior shoulder replacements
            // keep their surveyed positions, including the two access anchors.
            var source=lanes.ToDictionary(l=>l,l=>EM.HasComponent<ParkExteriorRail>(l)?
                EM.GetComponentData<ParkExteriorRail>(l).Original:EM.GetComponentData<Curve>(l).m_Bezier);
            var held=new HashSet<Entity>();
            var runs=new List<Entity[]>();
            if(EM.HasBuffer<LandfillCornerFenceHold>(area))
                foreach(var hold in EM.GetBuffer<LandfillCornerFenceHold>(area,true)){
                    var ids=hold.Replacements.ToArray();
                    foreach(var lane in ids)held.Add(lane);
                    if(ids.All(source.ContainsKey)&&ids.Any(l=>EM.HasComponent<ParkRoutePiece>(l)))runs.Add(ids);
                }
            var split=new Dictionary<Entity,List<(Bezier4x3 outside,Bezier4x3 top)>>();
            var changes=new Dictionary<Entity,Curve>();
            var fitted=new List<(Entity[] ids,List<(Bezier4x3 outside,Bezier4x3 top)> parts)>();
            foreach(var lane in lanes)
                if(!held.Contains(lane)&&!EM.HasComponent<Game.Objects.Attached>(lane)&&
                    !EM.HasComponent<Overridden>(lane)&&(!EM.HasBuffer<CutRange>(lane)||EM.GetBuffer<CutRange>(lane,true).Length==0))
                    runs.Add(new[]{lane});
            foreach(var run in runs){
                var b=source[run[0]];
                // The low wood prefab can draw only pickets on very short lanes.
                int count=run.Length==1?math.max(1,(int)math.round(MathUtils.Length(b)/6f)):run.Length;
                if(count>new LandfillCornerFenceHold().Replacements.Capacity)continue;
                var parts=new List<(Bezier4x3 outside,Bezier4x3 top)>();
                var tangent=math.normalizesafe(source[run.Last()].d.xz-b.a.xz);
                float3 a=b.a;
                bool moved=false,valid=true;
                var outsideParts=new Bezier4x3[count];
                var targets=new float3[count+1];
                var offsets=new float[count+1];
                targets[0]=a;
                for(int k=0;k<count;k++){
                    var part=run.Length==1?MathUtils.Cut(b,new Bounds1(k/(float)count,(k+1f)/count)):source[run[k]];
                    outsideParts[k]=part;
                    targets[k+1]=k+1==count?part.d:Move(part.d,tangent);
                    offsets[k+1]=math.distance(targets[k+1].xz,part.d.xz);
                }
                // An intermittent slope below the steep-bank threshold is not
                // a toe anchor. Follow the measured upper shelf through a short
                // break within this same eligible lane, before limiting offsets.
                for(int left=1;left<count-1;left++){
                    if(offsets[left]<1||offsets[left+1]>0)continue;
                    int right=left+2;
                    while(right<count&&offsets[right]==0)right++;
                    if(right>=count||right-left>8||offsets[right]<1)continue;
                    var startLip=targets[left];var endLip=targets[right];
                    float span=math.distance(startLip.xz,endLip.xz);
                    if(span>48||!ClearSegment(startLip,endLip,math.min(startLip.y,endLip.y)-.6f))continue;
                    bool clear=true;
                    for(int k=left+1;k<right&&clear;k++){
                        var p=outsideParts[k-1].d.xz;
                        var q=math.lerp(startLip.xz,endLip.xz,(k-left)/(float)(right-left));
                        float reach=math.distance(p,q);
                        if(Height(q)<Height(p)+1 || reach<1){clear=false;break;}
                        for(float j=3;j<reach;j+=.5f)
                            if(!allowed.Contains((int2)math.round((math.lerp(p,q,j/reach)+h.Offset.xz)*h.Scale.xz))){clear=false;break;}
                    }
                    if(!clear)continue;
                    for(int k=left+1;k<right;k++){
                        targets[k]=GroundPost(math.lerp(startLip.xz,endLip.xz,(k-left)/(float)(right-left)));
                        offsets[k]=math.distance(targets[k].xz,outsideParts[k-1].d.xz);
                    }
                    Mod.log.Info($"PARK_CREST_SHELF posts={right-left-1} span={span:F2}");
                }
                // Seed both approaches before the panel length check. The radial
                // search below refines the climb. Neither pass moves the anchors.
                for(int k=1;k<count;k++)
                    offsets[k]=math.min(offsets[k],offsets[k-1]+.85f*MathUtils.Length(outsideParts[k-1]));
                for(int k=count-1;k>0;k--)
                    offsets[k]=math.min(offsets[k],offsets[k+1]+.85f*MathUtils.Length(outsideParts[k]));
                for(int k=0;k<count;k++){
                    var part=outsideParts[k];
                    var d=targets[k+1];
                    var shift=d.xz-part.d.xz;
                    if(math.length(shift)>offsets[k+1]+.001f){
                        var q=part.d.xz+math.normalizesafe(shift)*offsets[k+1];
                        d=new float3(q.x,Height(q),q.y);
                    }
                    moved|=math.distance(d,part.d)>.05f;
                    float3 Ground(float3 v)=>new float3(v.x,Height(v.xz),v.z);
                    var top=new Bezier4x3(a,Ground(math.lerp(a,d,1f/3)),Ground(math.lerp(a,d,2f/3)),d);
                    if(math.dot(d.xz-a.xz,part.d.xz-part.a.xz)<=0 || !math.isfinite(MathUtils.Length(top)) ||
                        MathUtils.Length(top)>MathUtils.Length(part)*3f){valid=false;break;}
                    for(int j=1;j<8;j++){
                        var p=MathUtils.Position(top,j/8f).xz;
                        if(math.distance(p,MathUtils.Position(part,j/8f).xz)>2 &&
                            !allowed.Contains((int2)math.round((p+h.Offset.xz)*h.Scale.xz)))valid=false;
                    }
                    parts.Add((part,top));
                    a=d;
                }
                if(!valid||!moved)continue;
                fitted.Add((run,parts));
            }
            // Join two verified crest runs across a shared boundary node. Never
            // bridge an opening or descend just because the original lane ended.
            float3 GroundPost(float2 p)=>new float3(p.x,Height(p),p.y);
            Bezier4x3 Panel(float3 a,float3 b)=>new Bezier4x3(a,
                GroundPost(math.lerp(a.xz,b.xz,1f/3)),GroundPost(math.lerp(a.xz,b.xz,2f/3)),b);
            bool ClearSegment(float3 a,float3 b,float floor){
                int steps=(int)math.ceil(math.distance(a.xz,b.xz)*2);
                if(steps<1||steps>160)return false;
                for(int j=0;j<=steps;j++){
                    var q=math.lerp(a.xz,b.xz,j/(float)steps);
                    if(!allowed.Contains((int2)math.round((q+h.Offset.xz)*h.Scale.xz))||Height(q)<floor)return false;
                }
                return true;
            }
            // Treat gentle alternatives as equivalent. Preserve the upper lip
            // before minimizing run length. Steeper climbs still compete on peak.
            const float gentle=.07f;
            float Rank(float peak)=>math.max(gentle,peak);
            float LipDistance(float2 p){
                float square=400f;
                foreach(var segment in contour){
                    var v=segment.end-segment.start;
                    float t=math.saturate(math.dot(p-segment.start,v)/math.max(.0001f,math.lengthsq(v)));
                    square=math.min(square,math.distancesq(p,segment.start+t*v));
                }
                return math.sqrt(square);
            }
            int joins=0;
            var ends=new List<(int run,bool reverse,int steps,float3 bottom,float3 high)>();
            for(int r=0;r<fitted.Count;r++){
                var parts=fitted[r].parts;
                foreach(bool reverse in new[]{false,true}){
                    var bottom=reverse?parts.Last().outside.d:parts[0].outside.a;
                    for(int k=2;k<=math.min(16,parts.Count/2);k++){
                        var p=reverse?parts[parts.Count-k].top.a:parts[k-1].top.d;
                        if(p.y-Height(bottom.xz)<1 || math.distance(p.xz,bottom.xz)>48)continue;
                        var next=reverse?parts[parts.Count-k-1].top.a:parts[k].top.d;
                        if(math.abs(next.y-p.y)>.35f)continue;
                        ends.Add((r,reverse,k,bottom,p));break;
                    }
                }
            }
            var joined=new HashSet<(int,bool)>();
            foreach(var a in ends)foreach(var b in ends){
                if(a.run>=b.run||math.distance(a.bottom.xz,b.bottom.xz)>.1f||
                    joined.Contains((a.run,a.reverse))||joined.Contains((b.run,b.reverse)))continue;
                float floor=math.min(a.high.y,b.high.y)-.45f;
                var mid=(a.high.xz+b.high.xz)*.5f;
                var dir=math.normalizesafe(mid-a.bottom.xz);
                var lateral=new float2(-dir.y,dir.x);
                float bestPeak=float.PositiveInfinity,bestRun=float.PositiveInfinity,bestLip=float.PositiveInfinity;
                float3 selected=default;
                // Score both legs, including the downhill side of the common post.
                for(int offset=0;offset<=16;offset++)for(int side=-8;side<=8;side+=2){
                    var joint=GroundPost(mid+dir*offset+lateral*side);
                    if(math.distance(joint.xz,a.bottom.xz)>40 ||
                        !ClearSegment(a.high,joint,floor)||!ClearSegment(b.high,joint,floor))continue;
                    bool Fits(float3 p,int k){
                        float span=math.distance(p,joint)/k;
                        return span>=3.5f && span<=9f;
                    }
                    if(!Fits(a.high,a.steps)||!Fits(b.high,b.steps))continue;
                    float peak=0,runLength=0;
                    bool CheckLeg(float3 p,int count){
                        float distance=math.distance(p.xz,joint.xz);
                        if(distance<3.5f*count)return false;
                        runLength+=distance;
                        var prev=joint;
                        for(int k=1;k<=count;k++){
                            var next=k==count?p:GroundPost(math.lerp(joint.xz,p.xz,k/(float)count));
                            var panel=Panel(prev,next);
                            float y=prev.y;
                            for(int j=1;j<=12;j++){
                                var q=MathUtils.Position(panel,j/12f);
                                float z=Height(q.xz);
                                if(math.abs(z-q.y)>.35f)return false;
                                peak=math.max(peak,math.abs(z-y)*12*count/distance);
                                y=z;
                            }
                            prev=next;
                        }
                        return true;
                    }
                    if(!CheckLeg(a.high,a.steps)||!CheckLeg(b.high,b.steps))continue;
                    if(Rank(peak)>Rank(bestPeak)+.0001f)continue;
                    float lip=LipDistance(joint.xz);
                    if(Rank(peak)<Rank(bestPeak)-.0001f || lip<bestLip-.05f ||
                        (math.abs(lip-bestLip)<=.05f && runLength<bestRun)){
                        bestLip=lip;
                        selected=joint;bestPeak=peak;bestRun=runLength;
                    }
                }
                if(math.isfinite(bestPeak)){
                    var joint=selected;
                    Mod.log.Info($"PARK_SHARED_RETURN runs={a.run}/{b.run} grade={bestPeak:F4} length={bestRun:F2}");
                    foreach(var e in new[]{a,b}){
                        var parts=fitted[e.run].parts;
                        var prev=joint;
                        for(int k=1;k<=e.steps;k++){
                            int i=e.reverse?parts.Count-k:k-1;
                            var next=k==e.steps?e.high:GroundPost(math.lerp(joint.xz,e.high.xz,k/(float)e.steps));
                            parts[i]=(parts[i].outside,e.reverse?Panel(next,prev):Panel(prev,next));
                            prev=next;
                        }
                        joined.Add((e.run,e.reverse));
                    }
                    joins++;
                }
            }
            // Compare diagonal returns on the finished height field. Minimize
            // peak grade, with a cost for extra length and an unchanged toe.
            int routed=0;
            foreach(var e in ends){
                if(joined.Contains((e.run,e.reverse)))continue;
                var parts=fitted[e.run].parts;
                int At(int k)=>e.reverse?parts.Count-1-k:k;
                float best=float.PositiveInfinity;
                List<Bezier4x3> route=null;
                float bestLength=float.PositiveInfinity;
                float bestDeviation=float.PositiveInfinity;
                void Consider(List<Bezier4x3> candidate,float peak,float length){
                    if(Rank(peak)>Rank(best)+.0001f)return;
                    float deviation=0;
                    foreach(var line in candidate){
                        var p=e.reverse?line.a:line.d;
                        if(p.y>=e.high.y-.6f)deviation=math.max(deviation,LipDistance(p.xz));
                    }
                    if(Rank(peak)<Rank(best)-.0001f || deviation<bestDeviation-.05f ||
                        (math.abs(deviation-bestDeviation)<=.05f && length<bestLength)){
                        best=peak;bestLength=length;route=candidate;bestDeviation=deviation;
                    }
                }
                for(int count=e.steps;count<=math.min(e.steps+4,parts.Count/2);count++){
                    var end=parts[At(count-1)].top;
                    var target=e.reverse?end.a:end.d;
                    if(math.abs(target.y-e.high.y)>.6f)continue;
                    var delta=target.xz-e.bottom.xz;
                    var side=math.normalizesafe(new float2(-delta.y,delta.x));
                    foreach(float bow in new float[]{0,-.08f,.08f,-.16f,.16f,-.24f,.24f,-.32f,.32f}){
                        var panels=new List<Bezier4x3>();
                        var prev=e.bottom;
                        float length=0,peak=0;
                        for(int k=1;k<=count;k++){
                            float t=k/(float)count;
                            var next=k==count?target:GroundPost(e.bottom.xz+t*delta+side*(math.length(delta)*bow*4*t*(1-t)));
                            float span=math.distance(prev.xz,next.xz);
                            if(span<3.5f||span>12f)break;
                            var panel=Panel(prev,next);
                            bool valid=true;
                            float y=Height(prev.xz);
                            for(int j=1;j<=12;j++){
                                var p=MathUtils.Position(panel,j/12f);
                                float z=Height(p.xz);
                                if((math.distance(p.xz,e.bottom.xz)>2 && !allowed.Contains((int2)math.round((p.xz+h.Offset.xz)*h.Scale.xz))) ||
                                    math.abs(z-p.y)>.35f){valid=false;break;}
                                peak=math.max(peak,math.abs(z-y)*12/span);
                                y=z;
                            }
                            if(!valid)break;
                            length+=span;
                            panels.Add(e.reverse?Panel(next,prev):panel);
                            prev=next;
                        }
                        // Rank on measured steepest segment first. Use length
                        // only to decide ties within height sampling precision.
                        if(panels.Count==count)Consider(panels,peak,length);
                    }
                }
                // Explore a full circle around the toe, then bend toward any valid
                // crest anchor. Keep one best predecessor per station and heading.
                // Each successive post is farther from the toe, preventing loops.
                var origin=e.bottom;
                var frontier=new List<(float3 post,float peak,float length,List<Bezier4x3> path)>{
                    (origin,0,0,new List<Bezier4x3>())};
                bool Segment(float3 from,float3 to,float bound,out float peak){
                    peak=0;
                    float span=math.distance(from.xz,to.xz);
                    if(span<3.5f||span>10f||math.abs(to.y-from.y)>span*bound+.05f)return false;
                    var panel=Panel(from,to);
                    float y=Height(from.xz);
                    for(int j=1;j<=16;j++){
                        var p=MathUtils.Position(panel,j/16f);
                        float z=Height(p.xz);
                        if((math.distance(p.xz,origin.xz)>2 && !allowed.Contains((int2)math.round((p.xz+h.Offset.xz)*h.Scale.xz))) ||
                            math.abs(z-p.y)>.35f)return false;
                        peak=math.max(peak,math.abs(z-y)*16/span);
                        if(peak>bound+.0001f)return false;
                        y=z;
                    }
                    return true;
                }
                // Stop the ramp search shortly after it reaches the crest.
                // Do not spend half the upper edge chasing a lower gradient.
                int slots=math.min(e.steps+4,parts.Count/2);
                // A climb may start on the adjacent flank before turning back
                // onto the bank. Sample a quadratic by distance, not parameter.
                // Keep the same original panel count and both endpoint anchors.
                for(int count=e.steps;count<=slots;count++){
                    var final=parts[At(count-1)].top;
                    var target=e.reverse?final.a:final.d;
                    if(math.abs(target.y-e.high.y)>.6f)continue;
                    var into=math.normalizesafe(target.xz-origin.xz);
                    var side=new float2(-into.y,into.x);
                    foreach(float along in new[]{-.65f,-.35f,0f,.3f,.65f,1f,1.35f})
                    foreach(int lateral in new[]{-52,-40,-32,-24,-16,-8,8,16,24,32,40,52}){
                        var control=math.lerp(origin.xz,target.xz,along)+side*lateral;
                        float2 Point(float t)=>math.lerp(math.lerp(origin.xz,control,t),math.lerp(control,target.xz,t),t);
                        var distance=new float[49];
                        for(int j=1;j<=48;j++)distance[j]=distance[j-1]+math.distance(Point((j-1)/48f),Point(j/48f));
                        float pitch=distance[48]/count;
                        if(pitch<3.5f||pitch>10)continue;
                        var candidate=new List<Bezier4x3>();var prev=origin;
                        float peak=0,length=0;int sample=1;
                        for(int j=1;j<=count;j++){
                            float station=pitch*j;
                            while(sample<48&&distance[sample]<station)sample++;
                            float f=(station-distance[sample-1])/math.max(.0001f,distance[sample]-distance[sample-1]);
                            var next=j==count?target:GroundPost(Point((sample-1+f)/48f));
                            if(!Segment(prev,next,Rank(best),out float local))break;
                            if(candidate.Count>0){
                                var last=candidate.Last();
                                var v=e.reverse?last.a.xz-last.d.xz:last.d.xz-last.a.xz;
                                if(math.dot(math.normalizesafe(v),math.normalizesafe(next.xz-prev.xz))<.5f)break;
                            }
                            peak=math.max(peak,local);length+=math.distance(prev.xz,next.xz);
                            candidate.Add(e.reverse?Panel(next,prev):Panel(prev,next));
                            prev=next;
                        }
                        if(candidate.Count==count)Consider(candidate,peak,length);
                    }
                }
                // Match search rings to the real span spacing, including restored
                // runs split into shorter panels. A fixed 5m stride missed anchors
                // spaced at 6m once the last connecting span exceeded 10m.
                int arrivals=0;
                float prior=best;
                var initialRing=frontier;
                // Fixed spacing keeps the last anchor reachable when the first
                // few posts are far from the toe or double back above it.
                foreach(float stride in new[]{0f,4.5f,6f,7.75f}){
                float radius=0;
                frontier=initialRing;
                for(int k=1;k<=slots && frontier.Count>0;k++){
                    var nextRing=new List<(float3 post,float peak,float length,List<Bezier4x3> path)>();
                    bool anchor=k>=e.steps;
                    var finish=parts[At(k-1)].top;
                    var tip=e.reverse?finish.a:finish.d;
                    float reach=math.distance(origin.xz,tip.xz);
                    float nextRadius=stride==0?math.clamp(reach,radius+3.6f,radius+8.5f):radius+stride;
                    int samples=math.min(320,math.max(32,(int)math.ceil(nextRadius*math.PI)));
                    if(anchor && math.abs(tip.y-e.high.y)<=.6f && reach>radius)arrivals++;
                    for(int j=anchor?-1:0;j<samples;j++){
                        float angle=j*(2*math.PI/samples);
                        var q=j<0?tip:GroundPost(origin.xz+new float2(math.cos(angle),math.sin(angle))*nextRadius);
                        if(j<0 && (math.abs(tip.y-e.high.y)>.6f || reach<=radius))continue;
                        if(j>=0&&!allowed.Contains((int2)math.round((q.xz+h.Offset.xz)*h.Scale.xz)))continue;
                        float score=Rank(best),dist=float.PositiveInfinity;
                        int pick=-1;
                        for(int i=0;i<frontier.Count;i++){
                            var f=frontier[i];
                            if(f.peak>score+.0001f||math.distancesq(f.post.xz,q.xz)>100)continue;
                            if(f.path.Count>0){
                                var last=f.path[f.path.Count-1];
                                var v=e.reverse?last.a.xz-last.d.xz:last.d.xz-last.a.xz;
                                if(math.dot(math.normalizesafe(v),math.normalizesafe(q.xz-f.post.xz))<.5f)continue;
                            }
                            if(!Segment(f.post,q,score,out float local))continue;
                            float steep=math.max(f.peak,local),length=f.length+math.distance(f.post.xz,q.xz);
                            if(steep<score-.0001f||(math.abs(steep-score)<=.0001f&&length<dist)){
                                score=steep;dist=length;pick=i;
                            }
                        }
                        if(pick<0)continue;
                        var start=frontier[pick];
                        var line=new List<Bezier4x3>(start.path){e.reverse?Panel(q,start.post):Panel(start.post,q)};
                        if(j>=0)nextRing.Add((q,score,dist,line));
                        else Consider(line,score,dist);
                    }
                    radius=nextRadius;
                    frontier=nextRing;
                }
                }
                // On steep flanks allow the climb to turn back towards the toe.
                // Keep different headings in each cell so a dead end on one
                // contour does not eliminate another approach to the same lip.
                if(best>.27f){
                    var beam=initialRing;
                    for(int k=1;k<=slots&&beam.Count>0;k++){
                        var finish=parts[At(k-1)].top;
                        var tip=e.reverse?finish.a:finish.d;
                        var candidates=new Dictionary<int3,(float3 post,float peak,float length,List<Bezier4x3> path)>();
                        foreach(var f in beam){
                            float2 heading=default;
                            if(k>1){
                                var last=f.path[k-2];
                                heading=math.normalizesafe(e.reverse?last.a.xz-last.d.xz:last.d.xz-last.a.xz);
                            }
                            bool Admissible(float3 q){
                                if(k>1&&math.dot(heading,math.normalizesafe(q.xz-f.post.xz))<.42f)return false;
                                if(q.y<f.post.y-.45f||q.y>e.high.y+.65f)return false;
                                foreach(var priorPanel in f.path){
                                    var u=priorPanel.a.xz;var v=priorPanel.d.xz-u;
                                    if(math.distancesq(q.xz,u+v*math.saturate(math.dot(q.xz-u,v)/math.max(.001f,math.lengthsq(v))))<9)return false;
                                }
                                return true;
                            }
                            if(k>=e.steps&&math.abs(tip.y-e.high.y)<=.6f&&Admissible(tip)&&Segment(f.post,tip,Rank(best),out float lastPeak)){
                                var line=new List<Bezier4x3>(f.path){e.reverse?Panel(tip,f.post):Panel(f.post,tip)};
                                Consider(line,math.max(f.peak,lastPeak),f.length+math.distance(f.post.xz,tip.xz));
                            }
                            if(k==slots||f.peak>Rank(best))continue;
                            int directions=k==1?48:9;
                            for(int j=0;j<directions;j++){
                                float angle=k==1?j*math.PI/24:math.atan2(heading.y,heading.x)+(j-4)*.27f;
                                var dir=new float2(math.cos(angle),math.sin(angle));
                                for(float stride=5;stride<10;stride+=2.25f){
                                    var q=GroundPost(f.post.xz+dir*stride);
                                    if(math.distance(q.xz,e.high.xz)>10*(slots-k)+24||!Admissible(q))continue;
                                    var key=new int3((int2)math.round(q.xz/4),((int)math.round(angle*4/math.PI)+16)%8);
                                    float bound=Rank(best);
                                    if(candidates.TryGetValue(key,out var old))bound=math.min(bound,old.peak);
                                    if(f.peak>bound||!Segment(f.post,q,bound,out float local))continue;
                                    float peak=math.max(f.peak,local);
                                    if(old.path!=null&&peak>=old.peak&&f.length+stride>=old.length)continue;
                                    var path=new List<Bezier4x3>(f.path){e.reverse?Panel(q,f.post):Panel(f.post,q)};
                                    candidates[key]=(q,peak,f.length+stride,path);
                                }
                            }
                        }
                        beam=candidates.Values.OrderBy(v=>Rank(v.peak)+.005f*math.distance(v.post.xz,e.high.xz)
                            +.018f*math.abs(e.high.y-v.post.y)).Take(64).ToList();
                    }
                    Mod.log.Info($"PARK_TURN_SEARCH run={e.run} reverse={e.reverse} best={best:F4}");
                }
                // Search the terrain independently of the exterior panel count.
                // The old route remains available if no gentler climb fits.
                int consumed=route?.Count??0;
                if(best>.27f){
                    var queue=new SortedSet<(float grade,float cost,int x,int y)>();
                    var states=new Dictionary<int2,(float grade,float cost,int2 parent)>();
                    var closed=new HashSet<int2>();
                    var zero=new int2(0,0);
                    states[zero]=(0,0,zero);
                    queue.Add((0,0,0,0));
                    var targetList=new List<(int count,float3 point)>();
                    for(int k=e.steps;k<=slots;k++){
                        var last=parts[At(k-1)].top;
                        var dest=e.reverse?last.a:last.d;
                        if(math.abs(dest.y-e.high.y)<=.6f)targetList.Add((k,dest));
                    }
                    float3 Node(int2 key)=>key.Equals(zero)?origin:GroundPost(origin.xz+(float2)key*2);
                    bool LinkGrade(float3 u,float3 v,float limit,out float peak){
                        peak=0;
                        float span=math.distance(u.xz,v.xz);
                        if(span<1.6f||span>6.5f||v.y<u.y-.55f||math.abs(v.y-u.y)>limit*span+.01f)return false;
                        var rail=Panel(u,v);
                        float prev=Height(u.xz);
                        int samples=(int)math.ceil(span*3);
                        for(int j=1;j<=samples;j++){
                            var p=MathUtils.Position(rail,j/(float)samples);
                            if(math.distancesq(origin.xz,p.xz)>4&&!allowed.Contains((int2)math.round((p.xz+h.Offset.xz)*h.Scale.xz)))return false;
                            var z=Height(p.xz);
                            peak=math.max(peak,math.abs(z-prev)*samples/span);
                            if(peak>limit||math.abs(z-p.y)>.3f)return false;
                            prev=z;
                        }
                        return true;
                    }
                    float win=Rank(best),costLimit=float.PositiveInfinity;
                    while(queue.Count>0&&closed.Count<3200){
                        var cur=queue.Min;queue.Remove(cur);
                        if(cur.grade>win)break;
                        var key=new int2(cur.x,cur.y);
                        if(!closed.Add(key))continue;
                        var p=Node(key);
                        var direction=math.normalizesafe(p.xz-Node(states[key].parent).xz);
                        foreach(var anchor in targetList){
                            var v=anchor.point;
                            if(math.distancesq(v.xz,p.xz)>42.25f||math.dot(direction,math.normalizesafe(v.xz-p.xz))<-.1f||
                               !LinkGrade(p,v,win,out float local))continue;
                            float peak=math.max(cur.grade,local),cost=cur.cost+math.distance(p.xz,v.xz);
                            if(peak>=win&&cost>=costLimit||peak>=Rank(best)&&costLimit==float.PositiveInfinity)continue;
                            var candidate=new List<Bezier4x3>();
                            float length=0;
                            for(var t=key;;t=states[t].parent){
                                var u=Node(t);
                                candidate.Add(e.reverse?Panel(v,u):Panel(u,v));
                                length+=math.distance(u.xz,v.xz);
                                if(t.Equals(zero))break;
                                v=u;
                            }
                            if(length>140||parts.Count-anchor.count+candidate.Count>new LandfillCornerFenceHold().Replacements.Capacity)continue;
                            candidate.Reverse();
                            win=peak;costLimit=cost;best=peak;bestLength=length;
                            route=candidate;consumed=anchor.count;bestDeviation=LipDistance(anchor.point.xz);
                        }
                        for(int dx=-2;dx<=2;dx++)for(int dy=-2;dy<=2;dy++){
                            var next=key+new int2(dx,dy);
                            if(closed.Contains(next)||math.lengthsq((float2)next)>1024)continue;
                            var v=Node(next);
                            float turn=math.dot(direction,math.normalizesafe(v.xz-p.xz));
                            if(turn<-.1f||v.y>e.high.y+.75f||v.y<origin.y-.75f)continue;
                            float cost=cur.cost+math.distance(p.xz,v.xz)+2*(1-turn);
                            bool seen=states.TryGetValue(next,out var old);
                            if(seen&&(cur.grade>old.grade||cur.grade==old.grade&&cost>=old.cost))continue;
                            if(!LinkGrade(p,v,seen?math.min(win,old.grade):win,out float local))continue;
                            float grade=Rank(math.max(cur.grade,local));
                            if(seen&&(grade>old.grade||grade==old.grade&&cost>=old.cost))continue;
                            states[next]=(grade,cost,key);queue.Add((grade,cost,next.x,next.y));
                        }
                    }
                    Mod.log.Info($"PARK_CLIMB run={e.run} reverse={e.reverse} cells={closed.Count} anchors={targetList.Count} capacity={new LandfillCornerFenceHold().Replacements.Capacity-parts.Count} rise={e.high.y-origin.y:F2} original={consumed} panels={route?.Count} grade={best:F4}");
                    if(route!=null&&consumed!=route.Count){
                        int first=e.reverse?parts.Count-consumed:0;
                        var top=parts.Select(part=>part.top).ToList();
                        top.RemoveRange(first,consumed);
                        top.InsertRange(first,e.reverse?route.AsEnumerable().Reverse():route);
                        var exterior=parts.Select(part=>part.outside).ToList();
                        void SplitLongest(List<Bezier4x3> list,int count){
                            while(list.Count<count){
                                int index=0;
                                for(int j=1;j<list.Count;j++)if(MathUtils.Length(list[j])>MathUtils.Length(list[index]))index=j;
                                var line=list[index];
                                list[index]=MathUtils.Cut(line,new Bounds1(0,.5f));
                                list.Insert(index+1,MathUtils.Cut(line,new Bounds1(.5f,1)));
                            }
                        }
                        SplitLongest(exterior,top.Count);
                        if(top.Count<exterior.Count){
                            SplitLongest(route,consumed);
                            top=parts.Select(part=>part.top).ToList();
                            top.RemoveRange(first,consumed);
                            top.InsertRange(first,e.reverse?route.AsEnumerable().Reverse():route);
                        }
                        parts.Clear();
                        for(int i=0;i<top.Count;i++)parts.Add((exterior[i],top[i]));
                    }
                }
                Mod.log.Info($"PARK_RADIAL run={e.run} reverse={e.reverse} previous={prior:F4} best={best:F4} slots={slots} candidates={arrivals}");
                if(route==null)continue;
                for(int k=0;k<route.Count;k++)parts[At(k)]=(parts[At(k)].outside,route[k]);
                Mod.log.Info($"PARK_RETURN run={e.run} reverse={e.reverse} grade={best:F4} length={bestLength:F2} spans={route.Count} lipDistance={bestDeviation:F2} toe={e.bottom.xz} crest={e.high.xz}");
                routed++;
            }
            Mod.log.Info($"PARK_RAMP terrainRoutes={routed} joined={joins}");
            foreach(var item in fitted){
                var parts=item.parts;
                // Keep real crest breaks. Only damp sub-pixel jitter.
                for(int pass=0;pass<1;pass++){
                    var old=parts.ToArray();
                    for(int i=1;i<parts.Count;i++){
                        var left=parts[i-1].top.a;var right=old[i].top.d;var p=old[i].top.a;
                        if(math.distance(p.xz,old[i].outside.a.xz)<2 ||
                            math.max(math.abs(left.y-p.y),math.abs(right.y-p.y))>.55f)continue;
                        var q=GroundPost((old[i-1].top.a.xz+2*p.xz+right.xz)*.25f);
                        if(math.distance(q,p)>.20f||!ClearSegment(left,q,p.y-.55f)||!ClearSegment(q,right,p.y-.55f))continue;
                        parts[i-1]=(old[i-1].outside,Panel(left,q));
                        parts[i]=(old[i].outside,Panel(q,right));
                    }
                }
                if(item.ids.Length==1||item.ids.Length!=parts.Count)split.Add(item.ids[0],parts);
                else for(int k=0;k<parts.Count;k++)changes.Add(item.ids[k],new Curve{m_Bezier=parts[k].top,m_Length=MathUtils.Length(parts[k].top)});
            }
            int total=changes.Count+split.Values.Sum(x=>x.Count);
            Mod.log.Info($"PARK_CREST site={site} contourHits={crestHits} eligible={crest.Count(x=>x)} routes={runs.Count} blocked={blocked} noRise={noRise} planned={total}");
            if(total==0)return "No clear crest route found. Existing fences kept. Check access, bank height and graded edges.";
            var currentStyle=EM.GetComponentData<PrefabRef>(fitted[0].ids[0]).m_Prefab;
            if(split.Count>0)InstallParkReturns(area,split);
            foreach(var lane in lanes){
                if(!changes.TryGetValue(lane,out var curve))continue;
                if(!EM.HasComponent<ParkExteriorRail>(lane))EM.AddComponentData(lane,new ParkExteriorRail{Original=source[lane]});
                EM.SetComponentData(lane,curve);
                EM.AddComponent<Updated>(lane);
                EM.AddComponent<BatchesUpdated>(lane);
            }
            FitParkPanels(area,currentStyle);
            Mod.log.Info($"PARK_CREST site={site} fitted={total} joined={joins} originalSpans={lanes.Length}");
            return $"Fitted {total} crest and connecting spans. Graded slopes keep their exterior fence.";
        }
    }
}
