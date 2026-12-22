// Landfill Lifecycle park adaptation, modified 2026-12-21. See NOTICE.md and LICENSE.
// Park registration. Companion setup adapted from Placemaker 51b39d1, GPL-3.0.
using System;
using System.IO;
using Colossal.Serialization.Entities;
using System.Collections.Generic;
using Game;
using Game.Common;
using Game.Modding;
using Game.Prefabs;
using Game.Net;
using Game.Buildings;
using Game.Creatures;
using Unity.Entities;
using Unity.Collections;
using Unity.Mathematics;
using Colossal.Mathematics;
using T=Game.Objects.Transform;
using S=Game.Objects.SpawnLocation;
using L=Game.Net.Lane;
using R=Game.Creatures.Resident;
using SL=Game.Net.SubLane;
using P=Game.Net.PedestrianLane;
using B=Game.Buildings.Building;
using O=Game.Objects.SubObject;
using U=Game.Net.UtilityLane;
using C=Game.Citizens;

namespace LandfillParks514 {
 public struct CityParkV18:IComponentData,ISerializable {
   public int version,id,layout; public float depth;
   public Entity spine,rails,a,b,c,d,e,f,first,last;
   public float3 left,right,mouth1,mouth2;
   public void Serialize<W>(W w) where W:IWriter {
     w.Write(version);w.Write(id);w.Write(layout);w.Write(depth);
     w.Write(spine);w.Write(rails);w.Write(a);w.Write(b);w.Write(c);w.Write(d);w.Write(e);w.Write(f);w.Write(first);w.Write(last);
     w.Write(left);w.Write(right);w.Write(mouth1);w.Write(mouth2);
   }
   public void Deserialize<Q>(Q r) where Q:IReader {
     r.Read(out version);if(version!=1)throw new InvalidDataException("Park layout version");
     r.Read(out id);r.Read(out layout);r.Read(out depth);
     r.Read(out spine);r.Read(out rails);r.Read(out a);r.Read(out b);r.Read(out c);r.Read(out d);r.Read(out e);r.Read(out f);r.Read(out first);r.Read(out last);
     r.Read(out left);r.Read(out right);r.Read(out mouth1);r.Read(out mouth2);
   }
 }
 internal static class ParkSystems {
    public static void OnLoad(UpdateSystem u){
      u.UpdateAfter<ParkHover,Game.Common.ModificationBarrier5>(SystemUpdatePhase.Modification5);
      u.UpdateBefore<ParkRender,Game.Rendering.PreCullingSystem>(SystemUpdatePhase.PreCulling);
      u.UpdateAt<BuildToolSystem>(SystemUpdatePhase.ToolUpdate);u.UpdateAt<Probe>(SystemUpdatePhase.PreTool);
      u.UpdateBefore<Register,PrefabInitializeSystem>(SystemUpdatePhase.PrefabUpdate);
      u.UpdateBefore<Install,Game.Buildings.InitializeSystem>(SystemUpdatePhase.Modification2);
    }
    
 }
 public partial class Register:GameSystemBase {
    protected override void OnUpdate(){World.GetExistingSystemManaged<Probe>()?.RegisterNow();}
 }
 public partial class Install:GameSystemBase {
    protected override void OnUpdate(){World.GetExistingSystemManaged<Probe>()?.InstallNow();}
 }
 // One controller per world. Definitions are shared by layout, never by site ID.
 public partial class ParkHover:GameSystemBase {
    protected override void OnUpdate()=>World.GetExistingSystemManaged<Probe>()?.MaintainHover();
 }
 public partial class ParkRender:GameSystemBase {
    protected override void OnUpdate(){World.GetExistingSystemManaged<Probe>()?.BeforeCamera();}
 }
 public partial class Probe:GameSystemBase {
    internal void MaintainHover(){foreach(var s in parks.Values)if(!removing||s!=trial)s.MaintainHover();}
    internal void BeforeCamera(){if(!removing&&!clearing&&trial!=null&&!trial.FromArchive)trial.BeforeCamera();}
    readonly Dictionary<int,Site> sites=new Dictionary<int,Site>();
    readonly Dictionary<int,Site> definitions=new Dictionary<int,Site>();
    EntityQuery humans;
    
    bool started,failed;
    
    void Report(string s){}
    protected override void OnCreate(){
       base.OnCreate();
       records=GetEntityQuery(typeof(ParkLedger));
       buildings=GetEntityQuery(typeof(Game.Buildings.Building),typeof(PrefabRef));
       humans=GetEntityQuery(typeof(R),typeof(HumanCurrentLane),typeof(T));
       foreach(var shape in Layout.Catalog)definitions.Add(shape.Key,new Site(World,humans,0,shape,null));
       Report("SESSION v18");
    }
    public void RegisterNow(){
       foreach(var def in definitions.Values)def.RegisterNow();
    }
    public void InstallNow(){
       if(!failed&&!ReadOnlyPark&&!removing&&!clearing)trial?.InstallNow();if(!failed)foreach(var site in sites.Values)site.InstallNow();
    }
    protected override void OnUpdate(){
      var gm=Game.SceneFlow.GameManager.instance;
      if(gm.gameMode!=GameMode.Game||gm.isGameLoading){if(started||trial!=null)EndSession();return;}
      if(!started){ReadCity();started=true;}
      if(ReadOnlyPark)return;
      if(!failed)try{RunTrial();}catch(Exception ex){LockInterrupted(ex);}
    }
 }
 internal sealed partial class Site {
    readonly World World;
    EntityManager EntityManager=>World.EntityManager;
    internal readonly Layout layout;
    readonly int Id;
    Site parent;
    float depth;
    Entity armA,armB;
    public bool Complete=>written&&links.Count==6&&step==5&&Ready();
    public Site(World world,EntityQuery query,int id,Layout shape,Site def){
       Id=id;layout=shape;World=world;humans=query;ps=World.GetOrCreateSystemManaged<PrefabSystem>();
       if(def==null)return;
       registered=true;prefab=def.prefab;visualPrefab=def.visualPrefab;spawnPrefab=def.spawnPrefab;fence=def.fence;
    }
    public void Start(Entity saved,Site prior,float distance){
       parent=prior;depth=distance;reload=saved!=Entity.Null;
       Log($"SESSION id={Id} layout={layout.Key} depth={depth} reload={reload}");
       if(reload){Adopt(saved);step=5;wait=16;}else step=1;
    }
    public IEnumerable<Entity> Members(){
       yield return park;yield return visual;yield return edge;yield return armA;yield return armB;
       foreach(var e in spawns)yield return e;
       foreach(var e in seats)yield return e;
       foreach(var e in rails)yield return e;
    }
    bool Live(Entity e)=>e!=Entity.Null&&M.Exists(e)&&!Has<Deleted>(e)&&!Has<Game.Tools.Temp>(e);
    public void CheckPopulation(IEnumerable<Site> active){
       int count=0,parks=0,owners=0,markers=0;
       foreach(var site in active)if(site.layout.Key==layout.Key)count++;
       using var all=ListOf(typeof(T),typeof(PrefabRef));
       foreach(var e in all){
          var p=Get<PrefabRef>(e).m_Prefab;
          if(p==prefab)parks++;
          if(p==visualPrefab)owners++;
          if(p==spawnPrefab)markers++;
       }
       Log($"POP layout={layout.Key} count={count} parks={parks} owners={owners} markers={markers}");
       if(parks!=count||owners!=count||markers!=2*count)throw new Exception("Leaked park objects");
    }
    public void Refresh(){
       lane=Entity.Null;
       foreach(var sl in M.GetBuffer<SL>(edge))if(Has<P>(sl.m_SubLane)&&Live(sl.m_SubLane)){lane=sl.m_SubLane;curve=Get<Curve>(lane);}
       Resolve();
    }
    public void Audit(string phase){
       Refresh();
       if(!Ready()||!Has<Game.Tools.Hidden>(park)||Get<CityParkV18>(park).id!=Id)throw new Exception("Lost park "+Id);
       foreach(var e in Members())if(!Live(e))throw new Exception("Missing member "+e);
       foreach(var e in spawns)if(Get<Owner>(e).m_Owner!=park)throw new Exception("Marker owner");
       foreach(var e in rails)if(Get<Owner>(e).m_Owner!=visual)throw new Exception("Fence owner");
       foreach(var e in seats){
          var l=Get<S>(e).m_ConnectedLane1;
          if(!Live(l)||!Has<P>(l))throw new Exception("Unlinked seat");
          bool linked=false;
          foreach(var a in M.GetBuffer<Game.Objects.ConnectedActivityLocation>(Get<Owner>(l).m_Owner))
             if(a.m_ActivityLocation==e)linked=true;
          if(!linked)throw new Exception("Missing activity link");
       }
       Log($"AUDIT {phase} park={park} fence={visual} paths={edge},{armA},{armB} links=6");
       Inventory(false);
    }
    readonly HashSet<Entity> privateNodes=new HashSet<Entity>(),sharedNodes=new HashSet<Entity>(),touch=new HashSet<Entity>();
    public string Blocker(){
       privateNodes.Clear();sharedNodes.Clear();touch.Clear();
       var paths=new HashSet<Entity>{edge,armA,armB};
       var spine=Get<Edge>(edge);privateNodes.Add(spine.m_Start);privateNodes.Add(spine.m_End);
       if(privateNodes.Count!=2)return "Invalid spine";
       foreach(var path in paths){
          var pair=Get<Edge>(path);
          foreach(var node in new[]{pair.m_Start,pair.m_End}){
             if(!Live(node)||!M.HasBuffer<ConnectedEdge>(node))return "Missing path node";
             if(!privateNodes.Contains(node))sharedNodes.Add(node);
             foreach(var c in M.GetBuffer<ConnectedEdge>(node)){
                if(!Live(c.m_Edge)||paths.Contains(c.m_Edge))continue;
                if(privateNodes.Contains(node))return "Dependent path at junction";
                touch.Add(c.m_Edge);
             }
          }
       }
       if(sharedNodes.Count!=2)return "Unexpected junctions";
       if(M.HasBuffer<LocationVisitor>(park)&&M.GetBuffer<LocationVisitor>(park).Length>0)return "Occupied park";
       using var walkers=humans.ToEntityArray(Allocator.Temp);
       foreach(var h in walkers){
          if(Has<Game.Common.Target>(h)&&Get<Game.Common.Target>(h).m_Target==park)return "Visitor approaching";
          if(Has<Divert>(h)&&seats.Contains(Get<Divert>(h).m_Target))return "Bench in use";
          var l=Get<HumanCurrentLane>(h).m_Lane;
          if(Has<Owner>(l)&&paths.Contains(Get<Owner>(l).m_Owner))return "Occupied path";
       }
       return null;
    }
    // Adapted from Placemaker GroupRemovalSystem: allow native deletion to cascade,
    // then refresh only the surviving junctions and their attached edges.
    public void Remove(){
       if(Has<Game.Companies.WorkProvider>(park)){
          var wp=Get<Game.Companies.WorkProvider>(park);wp.m_MaxWorkers=0;Put(park,wp);
       }
       foreach(var e in seats)Put(e,new Deleted());
       foreach(var e in new[]{park,visual,edge,armA,armB})Put(e,new Deleted());
       foreach(var n in privateNodes)Put(n,new Deleted());
       foreach(var n in sharedNodes)Put(n,new Updated());
       foreach(var e in touch)Put(e,new Updated());
       Log($"DELETE id={Id} exclusiveNodes={privateNodes.Count} keptNodes={sharedNodes.Count} refreshed={touch.Count}");
    }
    public void CheckGone(){
       int gone=0;
       foreach(var e in Members()){if(M.Exists(e)&&!Has<Deleted>(e))throw new Exception("Surviving member "+e);gone++;}
       foreach(var n in privateNodes)if(Live(n))throw new Exception("Orphan node");
       foreach(var e in sharedNodes)if(!Live(e))throw new Exception("Shared node missing");
       foreach(var e in touch)if(!Live(e))throw new Exception("Shared edge missing");
       Log($"GONE members={gone} privateNodes=2 sharedNodes=2");
    }

    Entity prefab,visualPrefab,visual;
    MarkerObjectPrefab visualSource,walkMarker;
    bool Allowed()=>Game.SceneFlow.GameManager.instance.gameMode==GameMode.Game &&
        !Game.SceneFlow.GameManager.instance.isGameLoading;
    bool reload,written;
    internal bool registered;
    CityParkV18 record;
    float3[] expected=new float3[6];
    Entity[] refs;
    void SaveLayout(){
       record=new CityParkV18{version=1,id=Id,spine=edge,rails=visual,left=left,right=right,mouth1=mouth1,mouth2=mouth2,
          a=seats[0],b=seats[1],c=seats[2],d=seats[3],e=seats[4],f=seats[5]};
       for(int i=0;i<6;i++)expected[i]=Get<T>(seats[i]).m_Position;
       Inventory(false);if(!Ready())throw new Exception("Not ready");
       record.layout=layout.Key;record.depth=depth;record.first=armA;record.last=armB;Put(park,record);written=true;Log("CITY RECORD attached "+park);
    }
    void Adopt(Entity p){
       park=p;record=Get<CityParkV18>(p);
       if(record.version!=1||record.id!=Id||Get<PrefabRef>(p).m_Prefab!=prefab)throw new Exception("Wrong park");
       visual=record.rails;armA=record.first;armB=record.last;left=record.left;right=record.right;mouth1=record.mouth1;mouth2=record.mouth2;
       refs=new[]{record.a,record.b,record.c,record.d,record.e,record.f};
       for(int i=0;i<6;i++)expected[i]=Get<T>(refs[i]).m_Position;
       foreach(var sl in M.GetBuffer<SL>(record.spine))if(Has<P>(sl.m_SubLane))curve=Get<Curve>(sl.m_SubLane);
       Inventory(true);
       if(edge!=record.spine||visual!=record.rails||!Ready())throw new Exception("Invalid city links");
       for(int i=0;i<6;i++)if(seats[i]!=refs[i])throw new Exception("Seat ownership mismatch");
       Log($"CITY RECORD adopted id={record.id} park={park} spine={edge} owner={visual} layout={record.layout}");
       written=true;
    }
    Entity Lookup<Q>(string name) where Q:PrefabBase{
       using var all=ListOf(typeof(PrefabData));
       foreach(var p in all)if(ps.TryGetPrefab<Q>(p,out var obj)&&obj!=null&&obj.name==name)return p;
       return Entity.Null;
    }
    bool Prepare(){
       if(registered)return false;
       var garden=Lookup<BuildingPrefab>("CityPark05");if(garden==Entity.Null)return false;
       fence=Lookup<NetLanePrefab>("FenceIndustrialLow01");if(fence==Entity.Null)return false;
       spawnPrefab=Lookup<MarkerObjectPrefab>("Integrated Passenger Ship Stop");if(spawnPrefab==Entity.Null)return false;
       var a=new float3(18.38f,0,.413f);curve=new Curve{m_Bezier=new Bezier4x3(a,a/3,-a/3,-a),m_Length=36.77f};CreateSources();return true;
    }
    void Inventory(bool adopt){
       int parks=0,owners=0,markers=0,benches=0;
       var found=new Entity[6];
       using var all=ListOf(typeof(T),typeof(PrefabRef));
       foreach(var e in all){
         var p=Get<PrefabRef>(e).m_Prefab;
         var pos=Get<T>(e).m_Position;
         if(p==prefab&&e==park){parks++;if(adopt)park=e;Log($"PARK live={e} hidden={Has<Game.Tools.Hidden>(e)} delta={math.distance(pos,Center())}");}
         if(p==visualPrefab&&e==visual){owners++;if(adopt)visual=e;}
         if(p==spawnPrefab&&Has<Owner>(e)&&Get<Owner>(e).m_Owner==park)markers++;
         if(math.distance(pos,At(.5f))>40||!Has<S>(e))continue;
         if(!ps.TryGetPrefab<PrefabBase>(p,out var obj)||obj.name!="GardenBench01")continue;
         for(int i=0;i<6;i++)if(math.distance(pos,expected[i])<.6f){found[i]=e;benches++;break;}
       }
       int paths=0;int bits=0;Entity mid=Entity.Null;
       using var nets=ListOf(typeof(Edge),typeof(PrefabRef),typeof(SL));
       foreach(var e in nets){
         var p=Get<PrefabRef>(e).m_Prefab;
         if(!Has<PathwayData>(p)||!ps.TryGetPrefab<PrefabBase>(p,out var o)||o.name!="Pavement Path")continue;
         foreach(var sl in M.GetBuffer<SL>(e)){
           var l=sl.m_SubLane;if(!Has<P>(l)||!Has<Curve>(l))continue;
           var c=Get<Curve>(l);var pt=MathUtils.Position(c.m_Bezier,.5f);
           int bit=math.distance(pt,At(.5f))<1?2:math.distance(pt,(left+mouth1)*.5f)<4?1:math.distance(pt,(right+mouth2)*.5f)<4?4:0;
           if(bit==0)continue;
           if(bit==1){if(armA!=Entity.Null&&armA!=e)throw new Exception("Wrong arm A");armA=e;}
           if(bit==4){if(armB!=Entity.Null&&armB!=e)throw new Exception("Wrong arm B");armB=e;}
           paths++;bits|=bit;Log($"EDGE bit={bit} lane={l} a={c.m_Bezier.a} d={c.m_Bezier.d} length={c.m_Length}");
           if(bit==2){mid=l;if(adopt){lane=l;edge=e;curve=c;}}
         }
       }
       Log($"INVENTORY reload={adopt} park={parks} fenceOwners={owners} markers={markers} benches={benches} paths={paths} mask={bits}");
       if(parks!=1||owners!=1||markers!=2||paths!=3||bits!=7||mid!=lane||benches!=6||!M.HasBuffer<SL>(visual)||!M.HasBuffer<SpawnLocationElement>(park))throw new Exception("Fixture inventory mismatch");
       if(adopt){installed=true;foreach(var e in found){if(e==Entity.Null)throw new Exception("Missing seat");seats.Add(e);Log($"BENCH placed={e} area=restored{seats.Count} frame={World.GetExistingSystemManaged<Game.Simulation.SimulationSystem>().frameIndex}");}}
       foreach(var s in M.GetBuffer<SL>(visual)){
          var l=s.m_SubLane;if(Has<Deleted>(l)||!Has<Curve>(l)||!Has<PrefabRef>(l)||Get<PrefabRef>(l).m_Prefab!=fence)continue;
          if(adopt)rails.Add(l);
          var c=Get<Curve>(l);Log($"RAIL a={c.m_Bezier.a} d={c.m_Bezier.d}");
       }
       Resolve();
       Log($"VERIFY ready={Ready()} hidden={Has<Game.Tools.Hidden>(park)} provider={Has<Game.Buildings.LeisureProvider>(park)} rails={rails.Count} owned={Has<Owner>(spawns[0])&&Has<Owner>(spawns[1])&&Get<Owner>(spawns[0]).m_Owner==park&&Get<Owner>(spawns[1]).m_Owner==park}");
       if(adopt&&!Has<Game.Tools.Hidden>(park)){Put(park,new Game.Tools.Hidden());Log("RESTORE hidden flag only");}
    }
    public void RegisterNow(){
      if(step<0||registered)return;
      {try{if(!Prepare())return;}catch(Exception x){Log("STOP preload "+x);step=-1;return;}}
      
      try{
        if(!ps.AddPrefab(walkMarker))throw new Exception("Walk marker registration failed");
        spawnPrefab=ps.GetEntity(walkMarker);
        if(!ps.AddPrefab(visualSource))throw new Exception("Fence registration failed");
        visualPrefab=ps.GetEntity(visualSource);
        if(!ps.AddPrefab(clone))throw new Exception("Registration failed");
        prefab=ps.GetEntity(clone);registered=true;Log($"Registered {prefab} reload={reload}");
      }catch(Exception e){Release();step=-1;Log("STOP "+e);}
    }
    public void InstallNow(){
      if(dead||step!=4||!Allowed())return;
      try{step=5;Place(prefab);wait=0;}catch(Exception e){Release();step=-1;Log("STOP "+e);}
    }
    
    [System.Diagnostics.Conditional("PARK_DIAGNOSTICS")] void Log(string v)=>LANDFILLLIFECYCLE.Mod.log.Info(v);
    PrefabSystem ps;
    Entity edge,lane,park,spawnPrefab,fence;
    Entity[] spawns=new Entity[2];
    BuildingPrefab clone;
    int step,wait,tick,passA,passB;
    EntityQuery humans;
    List<Entity> rails=new List<Entity>();
    Dictionary<Entity,Crossing> trips=new Dictionary<Entity,Crossing>();
    HashSet<Entity> seen=new HashSet<Entity>();



    uint initialFrame;
    float3 mouth1,mouth2,inward;
    Entity street,sideEdge; HashSet<Entity> sideWalkers=new HashSet<Entity>();
    List<Entity> seats=new List<Entity>();
    HashSet<Entity> links=new HashSet<Entity>();

    class Visit {public Entity citizen,goal,seat;public float3 pos;public uint start,last;public bool dwell,sat;public uint report;}
    Dictionary<Entity,Visit> stops=new Dictionary<Entity,Visit>();
    HashSet<Entity> entered=new HashSet<Entity>(),baseVisitors=new HashSet<Entity>(),footfall=new HashSet<Entity>();
    bool installed;
    uint nextScan;

    void InstallSeats(uint f){
       installed=true;
       using var options=ListOf(typeof(SpawnLocationData),typeof(ObjectData),typeof(PrefabData));
       Entity best=Entity.Null;int rank=0;
       foreach(var p in options){
         var data=Get<SpawnLocationData>(p);
         if((data.m_ActivityMask.m_Mask & new ActivityMask(ActivityType.BenchSitting).m_Mask)==0||!Get<ObjectData>(p).m_Archetype.Valid)continue;
         if(!ps.TryGetPrefab<ObjectPrefab>(p,out var obj)||obj is MarkerObjectPrefab)continue;
         var name=obj.name.Replace(" ","").ToLowerInvariant();
         if(!name.Contains("bench"))continue;
         int priority=name=="gardenbench01"?5:name.StartsWith("gardenbench")?4:name.StartsWith("campgroundbench")?3:1;
         if(priority>rank){rank=priority;best=p;Log($"BENCH candidate={obj.name} mask={data.m_ActivityMask.m_Mask} prefab={p}");}
       }
       if(best==Entity.Null){Log("NO FUNCTIONAL BENCH");return;}
       void Add(float3 center,float3 outwards,string area){
          var pos=center+outwards*2.7f;
          var e=Make(best,pos);var tr=Get<T>(e);tr.m_Rotation=quaternion.LookRotationSafe(-outwards,new float3(0,1,0));Put(e,tr);
          seats.Add(e);Log($"BENCH placed={e} area={area} frame={f} pos={pos}");
       }
       float3 along=math.normalize(mouth2-mouth1);
       Add(At(layout.Seat),inward,"interiorA");Add(At(1-layout.Seat),inward,"interiorB");
       Add(math.lerp(mouth1,left,.46f),along,"approachA");Add(math.lerp(mouth2,right,.46f),-along,"approachB");
       if(parent!=null){Add(math.lerp(mouth1,left,.77f),along,"outerA");Add(math.lerp(mouth2,right,.77f),-along,"outerB");return;}
       Add(math.lerp(mouth1,mouth2,.22f),inward,"sidewalkA");Add(math.lerp(mouth1,mouth2,.78f),inward,"sidewalkB");
    }
    void Scan(uint f){
      if(f<nextScan)return;nextScan=f+64;
      using var cits=ListOf(typeof(C.Citizen),typeof(C.CurrentBuilding));
      foreach(var c in cits){
        Entity b=Get<C.CurrentBuilding>(c).m_CurrentBuilding;
        if(b==park&&entered.Add(c))Log($"ARRIVAL citizen={c} frame={f}");
        if(stock!=Entity.Null&&b==stock&&baseVisitors.Add(c))Log($"STOCK citizen={c} frame={f}");
      }
      foreach(var e in seats){
        if(!Has<S>(e)||!Has<T>(e)||Has<Deleted>(e))continue;
        var l=Get<S>(e).m_ConnectedLane1;
        if(!Has<P>(l)||!Has<Owner>(l))continue;
        var owner=Get<Owner>(l).m_Owner;
        if(seats.IndexOf(e)>=4)sideEdge=owner;if(!M.HasBuffer<Game.Objects.ConnectedActivityLocation>(owner))continue;
        foreach(var a in M.GetBuffer<Game.Objects.ConnectedActivityLocation>(owner))
          if(a.m_ActivityLocation==e&&links.Add(e))Log($"LINK seat={e} lane={l} owner={owner} street={owner==street} frame={f}");
      }
    }
    HashSet<Entity> ambient=new HashSet<Entity>(),low=new HashSet<Entity>();
    void Watch(Entity h,Entity c,uint f){
      var cur=Get<HumanCurrentLane>(h).m_Lane;
      if(cur==lane&&footfall.Add(h))Log($"PATH human={h} citizen={c} frame={f}");
      if(!installed)return; if((cur==lane||Has<Owner>(cur)&&Get<Owner>(cur).m_Owner==sideEdge)&&Has<C.Citizen>(c)&&Get<C.Citizen>(c).GetLeisureCounter()<11&&low.Add(h))Log($"LOW human={h} frame={f}"); if(Has<Owner>(cur)&&Get<Owner>(cur).m_Owner==sideEdge&&sideWalkers.Add(h))Log($"FRONT human={h} citizen={c} frame={f}"); bool has=Has<Divert>(h); if(!has&&!stops.ContainsKey(h))return;
      var d=has?Get<Divert>(h):default;
      var goal=Has<Game.Common.Target>(h)?Get<Game.Common.Target>(h).m_Target:Entity.Null;
      if(d.m_Purpose==C.Purpose.Leisure && !seats.Contains(d.m_Target)&&Has<PrefabRef>(d.m_Target)&&Has<HumanNavigation>(h)){
        var p=Get<PrefabRef>(d.m_Target).m_Prefab;
        if(Has<SpawnLocationData>(p)&&(Get<SpawnLocationData>(p).m_ActivityMask.m_Mask & new ActivityMask(ActivityType.BenchSitting).m_Mask)!=0&&(d.m_Data&0x40000000)!=0&&ambient.Add(h)){
           var n=Get<HumanNavigation>(h);
           Log($"REFERENCE human={h} nav={n.m_TargetActivity} last={n.m_LastActivity} bench={(int)ActivityType.BenchSitting} state={n.m_TransformState} frame={f}");
        }
      }
      bool active=d.m_Purpose==C.Purpose.Leisure&&seats.Contains(d.m_Target);
      if(!stops.TryGetValue(h,out var v)){
         if(!active)return;
         v=new Visit{citizen=c,goal=goal,seat=d.m_Target,start=f};stops[h]=v;
         Log($"DIVERT human={h} citizen={c} goal={goal} seat={v.seat} frame={f} lane={cur} distance={math.distance(Get<T>(h).m_Position,Get<T>(v.seat).m_Position)}");
      }
      if(c!=v.citizen||f-v.start>32000){stops.Remove(h);return;}
      var pos=Get<T>(h).m_Position;
      if(active){
        if(d.m_Target!=v.seat||!Has<T>(v.seat)||!Has<HumanNavigation>(h))return;
        var nav=Get<HumanNavigation>(h);
        bool atSeat=math.distance(pos,Get<T>(v.seat).m_Position)<2.5f;
        if((d.m_Data&0x40000000)!=0&&atSeat){
           if(!v.dwell){v.dwell=true;Log($"DWELL human={h} seat={v.seat} state={nav.m_TransformState} nav={nav.m_TargetActivity} last={nav.m_LastActivity} bench={(int)ActivityType.BenchSitting} frame={f}");}
           if(!v.sat&&nav.m_TargetActivity==(int)ActivityType.BenchSitting&&nav.m_LastActivity==nav.m_TargetActivity){
              v.sat=true;Log($"SIT state={nav.m_TransformState} human={h} seat={v.seat} frame={f}");
           }
           if(f>=v.report){v.report=f+120;Log($"ACTIVITY human={h} state={nav.m_TransformState} target={nav.m_TargetActivity} last={nav.m_LastActivity} frame={f}");}v.last=f;v.pos=pos;
        }
      }else if(!v.dwell){Log($"ABORT human={h} frame={f}");stops.Remove(h);}
      else if(d.m_Purpose==C.Purpose.None&&goal!=Entity.Null&&goal==v.goal&&Has<P>(cur)&&math.distance(pos,v.pos)>4){
         Log($"RESUME distance={math.distance(pos,v.pos)} lane={cur} human={h} citizen={c} seat={v.seat} goal={goal} sat={v.sat} frame={f} last={v.last}");stops.Remove(h);
      }
    }

    Entity stock;


    void Describe(Entity e){
       var p=Get<PrefabRef>(e).m_Prefab;
       ps.TryGetPrefab<PrefabBase>(p,out var obj);
       int n=M.HasBuffer<SpawnLocationElement>(e)?M.GetBuffer<SpawnLocationElement>(e).Length:0;
       int visitors=M.HasBuffer<LocationVisitor>(e)?M.GetBuffer<LocationVisitor>(e).Length:0;
       Log($"SITE {obj?.name} entity={e} road={Get<B>(e).m_RoadEdge} visitors={visitors} markers={n} hidden={Has<Game.Tools.Hidden>(e)} flags={Get<B>(e).m_Flags}");
       if(n>0)foreach(var sp in M.GetBuffer<SpawnLocationElement>(e)){
          if(!Has<S>(sp.m_SpawnLocation))continue;
          var l=Get<S>(sp.m_SpawnLocation).m_ConnectedLane1;
          Log($"MARK lane={l} pedestrian={Has<P>(l)}");
       }
    }
    void Control(){
      using var sites=ListOf(typeof(B),typeof(Game.Buildings.LeisureProvider),typeof(T),typeof(PrefabRef));
      float best=float.MinValue;
      foreach(var e in sites){
        if(e==park||!Has<ParkData>(Get<PrefabRef>(e).m_Prefab)||Has<Game.Tools.Hidden>(e))continue;
        Describe(e); if(!ps.TryGetPrefab<BuildingPrefab>(Get<PrefabRef>(e).m_Prefab,out var native)||native.name!="CityPark05")continue;
        var v=M.HasBuffer<LocationVisitor>(e)?M.GetBuffer<LocationVisitor>(e).Length:0;
        float score=(v>0?100000:0)+(Get<B>(e).m_RoadEdge!=Entity.Null?5000:0)-math.distance(Get<T>(e).m_Position,At(.5f));
        if(score>best){stock=e;best=score;}
      }
      Log("CONTROL "+stock);Describe(park);
    }
    Curve curve;
    float3 At(float t)=>MathUtils.Position(curve.m_Bezier,t);
    EntityManager M=>EntityManager;
    bool Has<Q>(Entity e) where Q:unmanaged,IComponentData=>M.HasComponent<Q>(e);
    Q Get<Q>(Entity e) where Q:unmanaged,IComponentData=>M.GetComponentData<Q>(e);
    void Put<Q>(Entity e,Q value) where Q:unmanaged,IComponentData {
       if(Has<Q>(e)) M.SetComponentData(e,value); else M.AddComponentData(e,value);
    }
    NativeArray<Entity> ListOf(params ComponentType[] types){
       using var q=M.CreateEntityQuery(new EntityQueryDesc{All=types,None=new[]{ComponentType.ReadOnly<Deleted>(),ComponentType.ReadOnly<Game.Tools.Temp>()}});
       return q.ToEntityArray(Allocator.Temp);
    }
    public void Tick(){
       if(step<0||step==1&&parent!=null&&parent.rails.Count!=6)return;
       try{
       if(step==1){if(++wait<60)return; if(!Trail())return;edge=lane=Entity.Null;Select();step=3;wait=0;return;}
       if(step<5){
         if(++wait%300==0)Log($"Waiting step={step} prefab={prefab}");
         if(step==3 && wait>=10 && Has<ObjectData>(visualPrefab) && Get<ObjectData>(visualPrefab).m_Archetype.Valid && Has<ObjectData>(prefab) && Get<ObjectData>(prefab).m_Archetype.Valid){
           step=4;Log("Ready to place");
         }
         return;
       }
       if(++wait<15)return;
       if(!reload&&wait==15) FinishSite();
       if(wait==65) Resolve();
       if(!reload&&!installed){
          foreach(var sl in M.GetBuffer<SL>(edge))if(Has<P>(sl.m_SubLane)){lane=sl.m_SubLane;curve=Get<Curve>(lane);}
          Resolve();
       }
       Observe();
      }catch(Exception e){Release();step=-1;Log("STOP "+e);throw;}
    }
    // Adapted from Placemaker BuildService.Emit / MakeCoursePos (GPL-3.0).
    // One U-shaped path on the disposable site. No direct road split.
    int phase;
    Entity pathPrefab;
    float3 left,right;
    Game.Tools.ToolSystem tools;
    BuildToolSystem tool;
    Game.Tools.ToolBaseSystem old;
    Game.Tools.CoursePos End(float3 p,float3 tangent,bool first)=>new Game.Tools.CoursePos{
       m_Position=p,m_Rotation=NetUtils.GetNodeRotation(tangent),m_CourseDelta=first?0:1,
       m_Flags=first?Game.Tools.CoursePosFlags.IsFirst:Game.Tools.CoursePosFlags.IsLast,m_ParentMesh=-1};
    Game.Tools.NetCourse DescribeCourse(float3 a,float3 d){
       var b=new Bezier4x3(a,math.lerp(a,d,1f/3),math.lerp(a,d,2f/3),d);
       return new Game.Tools.NetCourse{m_Curve=b,m_Length=MathUtils.Length(b),m_FixedIndex=-1,
         m_StartPosition=End(a,MathUtils.StartTangent(b),true),m_EndPosition=End(d,MathUtils.EndTangent(b),false)};
       }
    void Course(float3 a,float3 d,Bezier4x3? fitted=null){
       var def=M.CreateEntity();
       Put(def,new Game.Tools.CreationDefinition{m_Prefab=pathPrefab,m_RandomSeed=514});
       Put(def,new Updated());
       var course=DescribeCourse(a,d);
       if(fitted.HasValue){
         var walk=fitted.Value;
         course.m_Curve=walk;
         course.m_Length=MathUtils.Length(walk);
         course.m_StartPosition=End(a,MathUtils.StartTangent(walk),true);
         course.m_EndPosition=End(d,MathUtils.EndTangent(walk),false);
       }
       if(construction!=null){
         course.m_StartPosition.m_Flags|=Game.Tools.CoursePosFlags.FreeHeight;
         course.m_EndPosition.m_Flags|=Game.Tools.CoursePosFlags.FreeHeight;
       }
       Put(def,course);
       Log($"COURSE {a} -> {d}");
    }
    void Release(){
      if(tool!=null && tools.activeTool==tool)tools.activeTool=old??World.GetOrCreateSystemManaged<Game.Tools.DefaultToolSystem>();
    }
    bool Trail(){
      phase++;
      if(phase==1&&parent!=null){pathPrefab=parent.pathPrefab;tools=parent.tools;tool=parent.tool;old=tools.activeTool;if(!(old is Game.Tools.DefaultToolSystem))throw new Exception("Busy");tools.activeTool=tool;}
      if(phase==1&&parent==null){
        using var paths=ListOf(typeof(Edge),typeof(SL),typeof(PrefabRef));
        foreach(var e in paths){
          var p=Get<PrefabRef>(e).m_Prefab;
          if(Has<PathwayData>(p)&&ps.TryGetPrefab<PrefabBase>(p,out var obj)&&obj.name=="Pavement Path")pathPrefab=p;
          foreach(var sl in M.GetBuffer<SL>(e)){
            var l=sl.m_SubLane;
            if(!Has<P>(l)||!Has<Curve>(l))continue;
            var c=Get<Curve>(l);
            if(math.distance(MathUtils.Position(c.m_Bezier,.5f),new float3(297.87f,127.49f,247.68f))<.5f && math.abs(c.m_Length-66.84f)<2){curve=c;edge=e;lane=l;}
          }
        }
        if(pathPrefab==Entity.Null||lane==Entity.Null)throw new Exception("Source sidewalk missing");
        tools=World.GetOrCreateSystemManaged<Game.Tools.ToolSystem>();
        tool=World.GetOrCreateSystemManaged<BuildToolSystem>();old=tools.activeTool;
        if(!(old is Game.Tools.DefaultToolSystem))throw new Exception("Another tool active");
        tools.activeTool=tool;
      }
      if(phase<=3)return false;
      if(phase<14 && tools.activeTool!=tool)throw new Exception("Tool changed");
      if(phase==4&&parent!=null){inward=parent.inward;mouth1=parent.left;mouth2=parent.right;var shift=math.normalize(mouth2-mouth1)*layout.Offset;
        left=mouth1+inward*depth+shift;right=mouth2+inward*depth+shift;Course(mouth1,left);Course(left,right);Course(right,mouth2);}
      if(phase==4&&parent==null){
        var mid=At(.5f);var road=Get<Curve>(edge).m_Bezier;
        MathUtils.Distance(road.xz,mid.xz,out float t);
        float3 normal=math.normalize(new float3(mid.xz.x-MathUtils.Position(road,t).x,0,mid.z-MathUtils.Position(road,t).z));
        float3 a=At(.23f),d=At(.84f);
        left=a+normal*depth;right=d+normal*depth;
        mouth1=a;mouth2=d;inward=normal;street=edge;Course(a,left);Course(left,right);Course(right,d);
      }
      if(phase==10){
        using var q=M.CreateEntityQuery(typeof(Game.Tools.Temp),typeof(Edge),typeof(PrefabRef));
        using var arr=q.ToEntityArray(Allocator.Temp);int n=0;
        int oldPaths=0;
        foreach(var x in arr)if(Get<PrefabRef>(x).m_Prefab==pathPrefab){
          var src=Get<Game.Tools.Temp>(x).m_Original;
          if(src==Entity.Null)n++;else oldPaths++;
        }
        bool ok=tool.AllowApply&&n==3;
        Log($"PREVIEW paths={n} existing={oldPaths} allow={tool.AllowApply}");
        tool.Requested=ok?Game.Tools.ApplyMode.Apply:Game.Tools.ApplyMode.Clear;
        if(!ok){phase=1000;return false;}
      }
      if(phase==1001){Release();throw new Exception("Placement declined");}
      if(phase==14)Release();
      if(phase<40)return false;
      return true;
    }

    bool Through(Entity n)=>M.HasBuffer<ConnectedEdge>(n)&&M.GetBuffer<ConnectedEdge>(n).Length>=2;
    void Select(){
      using var paths=ListOf(typeof(Edge),typeof(PrefabRef),typeof(SL));
      float best=float.NegativeInfinity;int count=0;
      var busy=new HashSet<Entity>();
      using var walkers=humans.ToEntityArray(Allocator.Temp);
      var routed=new Dictionary<Entity,int>();
      foreach(var h in walkers){
        busy.Add(Get<HumanCurrentLane>(h).m_Lane);
        if(!M.HasBuffer<Game.Pathfind.PathElement>(h))continue;
        foreach(var element in M.GetBuffer<Game.Pathfind.PathElement>(h)){
           var l=element.m_Target;
           if(!Has<P>(l))continue;
           routed.TryGetValue(l,out var countOnLane);routed[l]=countOnLane+1;
        }
      }
      using var homes=ListOf(typeof(C.CurrentBuilding),typeof(C.Citizen),typeof(C.HouseholdMember));
      var origins=new List<float3>();
      foreach(var c in homes){
        if(Has<C.TravelPurpose>(c))continue;
        var building=Get<C.CurrentBuilding>(c).m_CurrentBuilding;
        if(Has<T>(building))origins.Add(Get<T>(building).m_Position);
      }
      foreach(var e in paths){
        bool pathOnly=Has<PathwayData>(Get<PrefabRef>(e).m_Prefab);
        count++;
        var ends=Get<Edge>(e);
        if(!pathOnly)continue;
        foreach(var s in M.GetBuffer<SL>(e)){
          var l=s.m_SubLane;
          if(!Has<P>(l)||!Has<Curve>(l))continue;
          var c=Get<Curve>(l); var b=c.m_Bezier;
          if(c.m_Length<22||c.m_Length>190||math.distance(b.a.xz,b.d.xz)<c.m_Length*.96f)continue;
          if(Get<P>(l).m_AccessRestriction!=Entity.Null||c.m_Length>105||math.distance(b.a.xz,b.d.xz)<c.m_Length*.992f)continue;
          if(!ps.TryGetPrefab<PrefabBase>(Get<PrefabRef>(e).m_Prefab,out var path))continue;
          string name=path.name.ToLowerInvariant();
          if(name.Contains("parking")||name.Contains("invisible")||name.Contains("highway"))continue;
          routed.TryGetValue(l,out int use);
          if(math.distance(MathUtils.Position(b,.5f),(left+right)*.5f)>3)continue; int low=0,high=0;
          foreach(var pos in origins){
            float d0=math.distance(pos,b.a),d1=math.distance(pos,b.d);
            if(math.min(d0,d1)<350){if(d0<d1)low++;else high++;}
          }
          float score=100-math.abs(70-c.m_Length)+(busy.Contains(l)?300:0)+(name.Contains("pav")||name.Contains("gravel")?90:0)
            +math.min(25,math.min(low,high))*20+math.min(30,low+high)*2+math.min(5,use)*400;
          if(math.distance((b.a.xz+b.d.xz)*.5f,new float2(-633,-137))<3)score-=5000;
          if(use>0||busy.Contains(l))score+=20000; if(!Through(ends.m_Start)||!Through(ends.m_End))score+=250; Log($"option {path.name} lane={l} routes={use} homes={low},{high} score={score} flags={Get<P>(l).m_Flags}");
          if(score>best){best=score;edge=e;lane=l;curve=c;}
        }
      }
      Log($"path edges={count} selected={edge} lane={lane} length={curve.m_Length}");
      if(lane==Entity.Null)throw new Exception("No suitable two-ended pedestrian path");
      if(ps.TryGetPrefab<PrefabBase>(Get<PrefabRef>(edge).m_Prefab,out var chosen))Log("path type="+chosen.name+" occupied="+busy.Contains(lane));
    }
    void CreateSources(){
      using var parks=ListOf(typeof(BuildingData),typeof(PrefabData));
      foreach(var p in parks){
        if(!ps.TryGetPrefab<BuildingPrefab>(p,out var b)||b.name!="CityPark05")continue;
        clone=(BuildingPrefab)b.Clone("LandfillParks514_v18_"+layout.Key);
        clone.AddOrGetComponent<Game.Prefabs.Attraction>();clone.AddOrGetComponent<Game.Prefabs.LeisureProfile>();clone.m_LotWidth=clone.m_LotDepth=1;
        clone.Remove<ObjectSubObjects>();clone.Remove<ObjectSubNets>();clone.Remove<ObjectSubLanes>();clone.Remove<ObjectSubAreas>();clone.Remove<UIObject>();clone.Remove<EffectSource>();clone.Remove<Unlockable>();
        var tf=clone.AddOrGetComponent<BuildingTerraformOverride>();tf.m_DontRaise=tf.m_DontLower=true;


        var sc=clone.AddOrGetComponent<ServiceConsumption>();sc.m_ElectricityConsumption=0;sc.m_WaterConsumption=0;sc.m_GarbageAccumulation=0;
        clone.Remove<ObsoleteIdentifiers>();clone.Remove<DefaultPolicies>();
        if(!ps.TryGetPrefab<ObjectPrefab>(spawnPrefab,out var marker))throw new Exception("missing marker object");
        var mesh=((MarkerObjectPrefab)marker).m_Mesh;
        walkMarker=UnityEngine.ScriptableObject.CreateInstance<MarkerObjectPrefab>();
        walkMarker.name="LandfillParks514 Pedestrian18_"+layout.Key;
        walkMarker.m_Mesh=mesh;
        var access=walkMarker.AddOrGetComponent<Game.Prefabs.SpawnLocation>();
        access.m_ConnectionType=RouteConnectionType.Pedestrian;
        access.m_RequireAuthorization=false;
        Log("new pedestrian marker, editor mesh only from "+marker.name);
        visualSource=UnityEngine.ScriptableObject.CreateInstance<MarkerObjectPrefab>();
        visualSource.name="LandfillParks514 Rails18_"+layout.Key;
        visualSource.m_Mesh=mesh;
        if(!ps.TryGetPrefab<NetLanePrefab>(fence,out var railPrefab))throw new Exception("No fence lane");
        var defs=new List<ObjectSubLaneInfo>();
        void Segment(float3 a,float3 b){
           a-=At(.5f);b-=At(.5f);
           int idx=2*defs.Count;
           defs.Add(new ObjectSubLaneInfo{m_LanePrefab=railPrefab,m_ParentMesh=new int2(-1),m_NodeIndex=new int2(idx,idx+1),
             m_BezierCurve=new Bezier4x3(a,math.lerp(a,b,1f/3),math.lerp(a,b,2f/3),b)});
        }
        foreach(var sign in new[]{-1f,1f}){
          Segment(At(layout.Gate)+Side()*sign*layout.HalfWidth,At(1-layout.Gate)+Side()*sign*layout.HalfWidth);
          foreach(var t in new[]{layout.Gate,1-layout.Gate})Segment(At(t)+Side()*sign*layout.HalfWidth,At(t)+Side()*sign*layout.Gap);
        }
        visualSource.AddOrGetComponent<ObjectSubLanes>().m_SubLanes=defs.ToArray();

        Log("clone source "+b.name);return;
      }
      throw new Exception("Missing park");
    }
    Entity Make(Entity p,float3 pos){
      var e=M.CreateEntity(Get<ObjectData>(p).m_Archetype);
      Put(e,new PrefabRef(p));Put(e,new T{m_Position=pos,m_Rotation=quaternion.identity});
      if(Has<PseudoRandomSeed>(e))Put(e,new PseudoRandomSeed(514));
      if(M.HasComponent<Game.Simulation.UpdateFrame>(e))M.SetSharedComponent(e,new Game.Simulation.UpdateFrame((uint)e.Index&15));
      Put(e,new Created());Put(e,new Updated());return e;
    }
    float3 Side()=>math.normalize(new float3(At(0).z-At(1).z,0,At(1).x-At(0).x));
    float3 Center()=>At(.5f)+Side()*5;
    void Place(Entity p){
      if(M.HasBuffer<AdditionalBuildingTerraformElement>(p))M.RemoveComponent<AdditionalBuildingTerraformElement>(p);
      if(Has<BuildingTerraformData>(p)){
         var tf=Get<BuildingTerraformData>(p);tf.m_FlatX0=tf.m_FlatX1=tf.m_FlatZ0=tf.m_FlatZ1=default;Put(p,tf);
      }
      park=Make(p,construction==null?Center():pad);Put(park,new Game.Tools.Hidden());
      if(construction==null){visual=Make(visualPrefab,At(.5f));
      if(!M.HasBuffer<SL>(visual))M.AddBuffer<SL>(visual);}
      if(!M.HasBuffer<O>(park))M.AddBuffer<O>(park);
      if(!M.HasBuffer<SpawnLocationElement>(park))M.AddBuffer<SpawnLocationElement>(park);
      if(!M.HasBuffer<SL>(park))M.AddBuffer<SL>(park);
    }
    void Resolve(){
      var a=M.GetBuffer<SpawnLocationElement>(park);
      if(a.Length!=2)return;
      Entity first=a[0].m_SpawnLocation,second=a[1].m_SpawnLocation;
      if(!Has<T>(first)||!Has<T>(second))return;
      int k=math.distance(Get<T>(first).m_Position,At(.4f))<math.distance(Get<T>(second).m_Position,At(.4f))?0:1;
      spawns[k]=first;spawns[1-k]=second;
    }
    void FinishSite(){
      float3 side=Side();
      Log($"native subobjects={M.GetBuffer<O>(park).Length} spawn list={M.GetBuffer<SpawnLocationElement>(park).Length}");
      if(M.GetBuffer<O>(park).Length==0 && M.GetBuffer<SpawnLocationElement>(park).Length==0){
        Log("Adding delayed owned markers for native ReferencesSystem");
        for(int i=0;i<2;i++){
           var e=Make(spawnPrefab,At(i==0?.4f:.6f));Put(e,new Owner(park));
           M.GetBuffer<O>(park).Add(new O{m_SubObject=e});
        }
      }
      Resolve();
      foreach(var part in M.GetBuffer<SL>(visual)){
         var v=part.m_SubLane;
         if(Has<PrefabRef>(v)&&Get<PrefabRef>(v).m_Prefab==fence && !Has<Deleted>(v))rails.Add(v);
      }
      Log("native fence sections="+rails.Count);
      if(rails.Count!=6)throw new Exception("Incomplete rails");
    }
    bool Ready(){
      if(!M.Exists(park)||!Has<B>(park)||!Has<Game.Buildings.LeisureProvider>(park)||M.GetBuffer<SpawnLocationElement>(park).Length!=2)return false;
      if(rails.Count!=6)return false;
      foreach(var e in rails)if(!M.Exists(e)||Has<Deleted>(e)||!Has<Curve>(e)||Has<Game.Tools.Hidden>(e))return false;
      for(int i=0;i<2;i++){
        var e=spawns[i];if(!Has<S>(e)||Has<Game.Creatures.CreatureSpawner>(e)||Get<S>(e).m_ConnectedLane1!=lane || math.abs(Get<S>(e).m_CurvePosition1-(i==0?.4f:.6f))*curve.m_Length>1.5f)return false;
        var all=M.GetBuffer<SpawnLocationElement>(park);
        if(all[0].m_SpawnLocation!=e && all[1].m_SpawnLocation!=e)return false;
      }
      return true;
    }
    void Observe(){
      tick++;
      if(tick<100 || tick%300==0)Resolve();
      bool ok=Ready();
      if(tick==1||tick==50||tick%300==0){
        int live=rails.FindAll(e=>M.Exists(e)&&!Has<Deleted>(e)&&!Has<Game.Tools.Hidden>(e)).Count;
        Log($"live rails={live} provider={Has<Game.Buildings.LeisureProvider>(park)} subobjects={M.GetBuffer<O>(park).Length} humans={humans.CalculateEntityCount()}");
        Log($"tick={tick} ready={ok} road={Get<B>(park).m_RoadEdge} spawns={M.GetBuffer<SpawnLocationElement>(park).Length} rails={rails.Count} A={passA} B={passB} targets={seen.Count}");
        foreach(var e in spawns)if(Has<S>(e))Log($"spawn={e} lane={Get<S>(e).m_ConnectedLane1} t={Get<S>(e).m_CurvePosition1}");
      }
      if(!ok){trips.Clear();return;}
      var frame=World.GetExistingSystemManaged<Game.Simulation.SimulationSystem>().frameIndex;
      if(tick<60)return;
      if(initialFrame==0){initialFrame=frame;Control();Log($"BASE frame={frame}");}
      if(!installed && frame-initialFrame>=120)InstallSeats(frame);
      Scan(frame);if(!reload&&!written&&links.Count==6)SaveLayout();
      if(tick%300==0){
        int n=M.HasBuffer<LocationVisitor>(park)?M.GetBuffer<LocationVisitor>(park).Length:-1;
        int vanilla=M.HasBuffer<LocationVisitor>(stock)?M.GetBuffer<LocationVisitor>(stock).Length:-1;
        Log($"STATUS hidden={Has<Game.Tools.Hidden>(park)} frame={frame} elapsed={frame-initialFrame} park={n} stock={vanilla} arrivals={entered.Count} other={baseVisitors.Count} walkers={footfall.Count} links={links.Count} seats={seats.Count}");
        foreach(var e in seats)Log($"SEAT {e} live={M.Exists(e)&&!Has<Deleted>(e)} lane={(Has<S>(e)?Get<S>(e).m_ConnectedLane1:Entity.Null)}");
      }
      using var people=humans.ToEntityArray(Allocator.Temp);
      foreach(var h in people){
        Entity c=Get<R>(h).m_Citizen;
        Watch(h,c,frame);bool aimed=Has<Game.Common.Target>(h)&&Get<Game.Common.Target>(h).m_Target==park;
        if(!aimed){trips.Remove(h);continue;}
        if(seen.Add(c))Log($"TARGET citizen={c} human={h} assigned=False frame={frame}");
        if(!trips.TryGetValue(h,out var t))trips[h]=t=new Crossing();
        bool on=Get<HumanCurrentLane>(h).m_Lane==lane;
        MathUtils.Distance(curve.m_Bezier,Get<T>(h).m_Position,out float f);
        var point=Get<T>(h).m_Position;
        float offset=math.distance(point,At(f));
        on &= offset<3;
        int old=t.gate;
        int pass=t.Observe(tick,f*curve.m_Length,curve.m_Length,aimed,on,ok,layout.Gate);
        if(t.gate!=0 && old!=t.gate)Log($"IN human={h} gate={t.gate} tick={tick} t={f} offset={offset} pos={point}");
        if(t.gate!=0 && !t.arrived && tick%10==0)Log($"WALK human={h} gate={t.gate} tick={tick} t={f} offset={offset}");
        if(pass!=0){if(pass==1)passA++;else passB++;Log($"INSIDE human={h} gate={pass} tick={tick} t={f} offset={offset} pos={point}");}
      }
    }
 }
}























