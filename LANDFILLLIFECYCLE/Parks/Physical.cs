// Landfill Lifecycle park adaptation, modified 2026-12-21. See NOTICE.md and LICENSE.
using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using Game;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Simulation;
using Game.Buildings;
using Game.Creatures;
using Colossal.Mathematics;
using Unity.Entities;
using Unity.Collections;
using Unity.Mathematics;
using Newtonsoft.Json.Linq;
using B=Game.Buildings.Building;
using C=Game.Citizens;
using T=Game.Objects.Transform;
using S=Game.Objects.SpawnLocation;
using O=Game.Objects.SubObject;
using P=Game.Net.PedestrianLane;
using SL=Game.Net.SubLane;
using R=Game.Creatures.Resident;
using Hidden=Game.Tools.Hidden;
namespace LandfillParks514 {
 public partial class Probe {
   Site trial;
   readonly JArray[] snapshots=new JArray[2];
   Site.Design[] validated=new Site.Design[2];
   internal bool ResetAfterLoad(){
     if(sites.Count!=0||trial!=null&&!trial.GoneAfterLoad())return false;
     ForgetJob();queued=-1;trial=null;permission=null;failed=false;started=false;drafts.Clear();
     Array.Clear(validated,0,2);Array.Clear(snapshots,0,2);
     return true;
   }
   int queued=-1;
   internal string ParkStatus=>clearing||removing?"Removing previous layout":trial?.Progress??(queued>=0?"Starting park construction":null);
   Func<bool> permission;
   internal void QueueSaved(int k,Func<bool> allowed){
      if(failed||!started||trial!=null||queued>=0||sites.Count!=0||validated[k]==null)throw new Exception("Design did not pass construction checks");
      permission=allowed;queued=k;
   }
   // Run only geometry and asset checks on a fresh instance. No ledger, tool switch or placement.
   internal void InspectCandidate(int k){
      if(validated[k]==null)throw new Exception("The current terrain, fence or path failed the construction checks.");
      var def=definitions[slot];
      var check=new Site(World,humans,201+k,def.layout,def);
      check.nearDoors=true;
      check.Inspect(validated[k],snapshots[k]);
   }
   void RunTrial(){
    if(rollbackWait>0){CheckRollback();return;}
    if(clearing||removing){ChangeStep();return;}
    if(trial!=null){
      if(trial.FromArchive||WaitForControl())return;
      bool wasVerified=trial.Verified;
      trial.Advance();trial.Measure();
      if(trial.FailedVerification){
        if(wasVerified)LockCompleted();
        else AttemptRollback(new Exception(trial.Progress));
      }
      else if(!wasVerified&&trial.Verified) SetPhase(ParkSafety.Built);
      return;
    }
    if(queued<0||held)return;
    if(permission==null||!permission()||World.GetExistingSystemManaged<SimulationSystem>().selectedSpeed!=0){if(rebuilding){blocked="Pause and reselect the original landfill to continue. Do not save.";return;}RollbackSite=JobSite;RollbackNotice="Build canceled before placement. Reselect this landfill and retry while paused.";LANDFILLLIFECYCLE.Mod.log.Warn("PARK_QUEUE_CANCELLED "+JobSite);queued=-1;permission=null;ForgetJob();return;}
    if(!rebuilding)permission=null;blocked=null;
    int k=queued;queued=-1;
    var def=definitions[slot];
    StartLedger();
    trial=new Site(World,humans,201+k,def.layout,def);
    trial.nearDoors=true;try{trial.Begin(validated[k],snapshots[k]);trial.Follow(StartSpeed);StartSpeed=0;}catch(Exception e){AttemptRollback(e);}
   }
 }
 internal sealed partial class Site {
  internal bool GoneAfterLoad()=>installed&&!Live(park)&&ownedPaths.All(e=>!Live(e));
  internal string Progress="Checking terrain and paths";
  internal void StopJob(Exception e){dead=true;EndTransient();Progress="Stopped / "+e.Message+" / Reload without saving";Log("FAIL "+e);}
  int cutCursor,seatCursor;
  readonly Dictionary<Entity,Bezier4x3> originalFence=new Dictionary<Entity,Bezier4x3>();

  // Keep the normal grading selection system. Retire only the selected panels in
  // its live replacement list before marking those same entities deleted.
  void OpenParkGates(){
    var area=cutOwner=Get<Owner>(cut[0]).m_Owner;
    Type type=null;foreach(var system in World.Systems)if(system.GetType().Name=="LandfillSurfacePrototype"){type=system.GetType().Assembly.GetType("LANDFILLLIFECYCLE.LandfillCornerFenceHold",true);break;}
    if(type==null)throw new Exception("Missing grading system");
    void Trim<Q>() where Q:unmanaged,IBufferElementData{
      if(!M.HasBuffer<Q>(area))throw new Exception("Missing grading fence record");
      var field=typeof(Q).GetField("Replacements",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance);
      var buffer=M.GetBuffer<Q>(area);
      var writes=new Dictionary<int,Q>();var tracked=new HashSet<Entity>();
      for(int i=0;i<buffer.Length;i++){
        object row=buffer[i];
        var list=(FixedList4096Bytes<Entity>)field.GetValue(row);
        var kept=new FixedList4096Bytes<Entity>();
        foreach(var e in list){
          if(!Live(e)||!Has<Owner>(e)||Get<Owner>(e).m_Owner!=area)throw new Exception("Stale fence inventory");
          if(cut.Contains(e))tracked.Add(e);else kept.Add(e);
        }
        if(kept.Length==list.Length)continue;
        if(kept.Length<3)throw new Exception("Choose a different opening on this short fence");
        field.SetValue(row,kept);writes.Add(i,(Q)row);
        Log($"HOLD index={i} original={list.Length} keep={kept.Length}");
      }
      if(tracked.Count!=cut.Count)throw new Exception("Unregistered gate panel");
      foreach(var w in writes)buffer[w.Key]=w.Value;
    }
    if(cut.Any(e=>!Live(e)||!Has<Owner>(e)||Get<Owner>(e).m_Owner!=area))throw new Exception("Gate ownership changed");
    var reverse=new HashSet<Entity>();
    var target=originalFence.ToDictionary(k=>k.Key,k=>k.Value);
    var ring=survey[1].Select(v=>new float2((float)v[0],(float)v[1])).ToArray();
    float Offset(Entity e){
      var x=MathUtils.Position(target[e],.5f).xz;float d=float.MaxValue;
      for(int j=0;j<ring.Length;j++)d=math.min(d,MathUtils.Distance(new Line2.Segment(ring[j],ring[(j+1)%ring.Length]),x,out float t));
      return d;
    }
    // Wind the connected perimeter like its outward extension. Open driveways stay open.
    var seed=target.Keys.OrderByDescending(Offset).First();
    var seen=new HashSet<Entity>{seed};var queue=new List<Entity>{seed};int cursor=0;
    while(cursor<queue.Count){
      var e=queue[cursor++];var b=target[e];
      for(int side=0;side<2;side++){
        var point=side==0?b.a:b.d;
        var next=originalFence.Keys.Where(x=>x!=e&&(math.distance(target[x].a.xz,point.xz)<.05f||math.distance(target[x].d.xz,point.xz)<.05f)).ToArray();
        if(next.Length!=1||!seen.Add(next[0]))continue;
        var n=next[0];var c=target[n];
        if(math.distance(side==0?c.a.xz:c.d.xz,point.xz)<.05f){
          target[n]=new Bezier4x3(c.d,c.c,c.b,c.a);reverse.Add(n);
        }
        queue.Add(n);
      }
    }
    int joins=0;
    foreach(var e in seen){
      var b=target[e];
      if(cut.Contains(e)||math.distance(b.a,b.d)>=1||!gates.Any(g=>math.distance(g.xz,b.a.xz)<13))continue;
      // A sub-metre return can fail to draw a mesh. Redistribute the two
      // adjacent spans without moving their far endpoints or opening a seam.
      var candidates=seen.Where(n=>n!=e&&!cut.Contains(n)&&math.distance(target[n].a.xz,b.d.xz)<.05f).ToArray();
      if(candidates.Length!=1)continue;
      var n=candidates[0];var c=target[n];
      float len=math.distance(b.a,c.d);
      if(len<3||len>6)continue;
      var mid=Snap(math.lerp(b.a,c.d,.5f));
      Bezier4x3 Line(float3 a,float3 d)=>new Bezier4x3(a,math.lerp(a,d,1f/3),math.lerp(a,d,2f/3),d);
      target[e]=Line(b.a,mid);target[n]=Line(mid,c.d);joins++;
    }
    var edits=target.Keys.Where(e=>!cut.Contains(e)&&!target[e].Equals(originalFence[e])).ToArray();
    foreach(var e in edits)if(!Live(e)||!Has<Game.Net.Lane>(e)||!Has<Owner>(e)||Get<Owner>(e).m_Owner!=area||!Get<Curve>(e).m_Bezier.Equals(originalFence[e]))throw new Exception("Fence edit no longer valid");
    RememberRails(area,edits);
    Action trim=Trim<Game.Net.SubLane>;
    trim.Method.GetGenericMethodDefinition().MakeGenericMethod(type).Invoke(trim.Target,null);
    afterRails=M.GetBuffer<LANDFILLLIFECYCLE.LandfillCornerFenceHold>(area,true).ToNativeArray(Allocator.Temp).ToArray();
    foreach(var e in edits){
      if(reverse.Contains(e)){
        var lane=Get<Game.Net.Lane>(e);var start=lane.m_StartNode;lane.m_StartNode=lane.m_EndNode;lane.m_EndNode=start;Put(e,lane);
      }
      var curve=Get<Curve>(e);curve.m_Bezier=target[e];curve.m_Length=MathUtils.Length(target[e]);Put(e,curve);originalFence[e]=target[e];
      Put(e,new BatchesUpdated());Put(e,new Updated());
    }
    foreach(var e in cut){Put(e,new BatchesUpdated());Put(e,new Deleted());}
    Log($"GATES retired={cut.Count} reverse={reverse.Count} joins={joins} connected={seen.Count}");
  }
  // Keep permanent rails as the sole visual source. Never edit a construction,
  // bulldoze or reshape preview. The game owns all temporary entities.
  Entity previewOwner;
  internal void MaintainHover(){
    if(dead||cutOwner==Entity.Null||!Live(cutOwner))return;
    if(previewOwner!=Entity.Null&&M.Exists(previewOwner)&&!Has<Deleted>(previewOwner))return;
    if(previewOwner!=Entity.Null){previewOwner=Entity.Null;Log("SELECTION released");}
    using var query=M.CreateEntityQuery(typeof(Game.Tools.Temp),typeof(Owner),typeof(Curve),typeof(Game.Net.Lane));
    if(query.IsEmptyIgnoreFilter)return;
    using var list=query.ToEntityArray(Allocator.Temp);
    var copies=new Dictionary<Entity,Entity>();
    Entity selected=Entity.Null;
    foreach(var e in list){
      var t=Get<Game.Tools.Temp>(e);
      if(Has<Deleted>(e)||t.m_Flags!=Game.Tools.TempFlags.Select||!originalFence.ContainsKey(t.m_Original)||cut.Contains(t.m_Original))continue;
      var owner=Get<Owner>(e).m_Owner;
      if(!Has<Game.Tools.Temp>(owner)||Get<Game.Tools.Temp>(owner).m_Original!=cutOwner||
        Get<Game.Tools.Temp>(owner).m_Flags!=Game.Tools.TempFlags.Select||Has<Deleted>(owner))continue;
      if(selected!=Entity.Null&&owner!=selected)return;
      selected=owner;
      if(!Live(t.m_Original)||!Get<Curve>(e).m_Bezier.Equals(originalFence[t.m_Original])||
         !Get<Curve>(t.m_Original).m_Bezier.Equals(originalFence[t.m_Original]))return;
      copies[t.m_Original]=e;
    }
    if(selected==Entity.Null||copies.Count!=originalFence.Count-(FromArchive?0:cut.Count))return;
    // Suppress only the stock area overlay. Grading owns the replacement meshes.
    Put(selected,new Hidden());Put(selected,new BatchesUpdated());
    previewOwner=selected;
    Log($"SELECTION stable {selected} rails={copies.Count}");
  }
  int lastHover=-1;
  void CheckSelection(){
    if(!M.Exists(cutOwner))return;
    using var query=M.CreateEntityQuery(typeof(Game.Tools.Temp),typeof(Owner),typeof(Curve),typeof(Game.Net.Lane));
    using var list=query.ToEntityArray(Allocator.Temp);
    int count=0,match=0;
    foreach(var e in list){
      if(Has<Deleted>(e)||Has<Hidden>(e)||Get<Game.Tools.Temp>(e).m_Flags!=Game.Tools.TempFlags.Select)continue;
      var owner=Get<Owner>(e).m_Owner;
      if(!Has<Game.Tools.Temp>(owner)||Get<Game.Tools.Temp>(owner).m_Original!=cutOwner)continue;
      count++;
      var original=Get<Game.Tools.Temp>(e).m_Original;
      if(originalFence.TryGetValue(original,out var b)&&!cut.Contains(original)&&b.Equals(Get<Curve>(e).m_Bezier))match++;
      else if(lastHover==0)Log($"EXTRA {e} prefab={Asset(e)} source={original} known={originalFence.ContainsKey(original)} cut={cut.Contains(original)} a={Get<Curve>(e).m_Bezier.a} d={Get<Curve>(e).m_Bezier.d}");
    }
    if(count!=lastHover){
      int permanent=originalFence.Count(k=>!cut.Contains(k.Key)&&Live(k.Key)&&!Has<Hidden>(k.Key)&&!Has<Overridden>(k.Key)&&Get<Curve>(k.Key).m_Bezier.Equals(k.Value));
      Log($"RETAINED {permanent} owner={previewOwner}");
      lastHover=count;Log($"HOVER visible={count} exact={match} expected={originalFence.Count-cut.Count}");}
  }
  Entity cutOwner;
  void AuditFence(string phase){
    Ground();int lost=0,changed=0,masked=0,expected=0;
    foreach(var pair in originalFence){
      var e=pair.Key;var c=pair.Value;
      if(cut.Contains(e)&&!Live(e)){expected++;continue;}
      if(!Live(e)||!Has<Curve>(e)){lost++;Log($"LOST {phase} {e}");continue;}
      var b=Get<Curve>(e).m_Bezier;
      if(!b.Equals(c))changed++;
      if(Has<Hidden>(e)||Has<Overridden>(e))masked++;
      if(!gates.Any(g=>math.distance(g.xz,b.a.xz)<15))continue;
      var mid=MathUtils.Position(b,.5f);
      Log($"RAIL {phase} {e} {Asset(e)} {b.a} {b.d} above={mid.y-Snap(mid).y:F2} hidden={Has<Hidden>(e)} overridden={Has<Overridden>(e)} cut={cut.Contains(e)}");
    }
    Log($"FENCE {phase} total={originalFence.Count} removed={expected} lost={lost} changed={changed} masked={masked}");
    if(lost+changed!=0)throw new Exception("Unexpected perimeter change");
  }
  bool resumed;
  internal bool nearDoors;
  readonly float2[] outward=new float2[2];
  readonly HashSet<Entity> external=new HashSet<Entity>();
  int internalCount;
  bool ReservePlan=>(int)construction.plan["kind"]==1;
  Design construction;JArray survey;float3 pad;float3[] gates=Array.Empty<float3>();
  List<(float3 a,float3 b)> sections=new List<(float3,float3)>();
  List<Entity> cut=new List<Entity>(),made=new List<Entity>();
  HashSet<Entity> ownedPaths=new HashSet<Entity>(),loopLanes=new HashSet<Entity>();
  Entity[] streets=new Entity[2];HashSet<Entity> existing=new HashSet<Entity>();
  int stage,frames;bool inspected;bool dead;
  TerrainHeightData heights;
  static float3 V(JToken p)=>new float3((float)p[0],(float)p[1],(float)p[2]);
  NetGeometryData pathDefaults;bool trialGeometry;
  void RestoreGeometry(){if(trialGeometry){Put(pathPrefab,pathDefaults);trialGeometry=false;}}
  void Ground(){heights=World.GetExistingSystemManaged<TerrainSystem>().GetHeightData(true);}
  float3 Snap(float3 p){p.y=TerrainUtils.SampleHeight(ref heights,p);return p;}
  void CheckCap(bool allowOverlay=true){
    Ground();var grid=survey[2][1];int n=0,up=0,down=0;float low=0;
    foreach(var c in survey[2][3]){
     var p=Snap(new float3((float)c[0]/(float)grid[0]-(float)grid[3],0,(float)c[1]/(float)grid[2]-(float)grid[4]));
     int h=(int)math.round((p.y+(float)grid[5])*(float)grid[1]);
     int diff=h-(int)survey[3][n++];if(diff<0)down++;if(diff>0)up++;low=math.min(low,diff/(float)grid[1]);
    }
    Log($"CAP samples={n} lower={down} higher={up} min={low}");
    if(down!=0){
      // Use the existing reload rule only after binding the entire placed path network.
      LANDFILLLIFECYCLE.Mod.log.Info($"PARK_CAP_CHANGE stage={stage} lower={down}/{n} higher={up} min={low} bound={builtPaths.Count}/{sections.Count} clock={UsedCityClock}");
      if(allowOverlay && !FromArchive && builtPaths.Count>0 && builtPaths.Count==sections.Count &&
         ownedPaths.SetEquals(builtPaths.Keys) && ownedPaths.All(e=>Live(e))){
        CheckParkOverlay();
        return;
      }
      throw new Exception("Terrain drift");
    }
  }
  // Preserve the plan's gate/junction nodes. Blend only simple two-way joins.
  readonly List<Bezier4x3> fittedWalks=new List<Bezier4x3>();
  void FitWalks(){
    fittedWalks.Clear();
    float3 Control(float3 p,float3 end){
      var delta=end-p;float length=math.length(delta.xz);
      var straight=math.lerp(p,end,1f/3);
      if(length<.05f)throw new Exception("Degenerate path section");
      var neighbors=sections.Where(s=>math.distance(p.xz,s.a.xz)<.02f||math.distance(p.xz,s.b.xz)<.02f)
        .Select(s=>math.distance(p.xz,s.a.xz)<.02f?s.b:s.a).ToArray();
      if(neighbors.Length!=2||gates.Any(g=>math.distance(g.xz,p.xz)<.02f))return straight;
      var prev=math.distance(neighbors[0].xz,end.xz)<.02f?neighbors[1]:neighbors[0];
      var incoming=math.normalizesafe(p.xz-prev.xz);
      var outgoing=delta.xz/length;
      if(math.dot(incoming,outgoing)<-.002f)throw new Exception("Path doubles back. Choose a different approach.");
      var ideal=p.xz+math.normalizesafe(incoming+outgoing)*(length/3f);
      // The maximum displacement of two cubic handles is 75% of their movement.
      var diff=ideal-straight.xz;
      straight.xz+=diff*math.min(1f,.54f/math.max(.001f,math.length(diff)));
      return straight;
    }
    foreach(var s in sections){
      for(int blend=3;blend>=0;blend--){
      float amount=blend/3f;
      var curve=new Bezier4x3(s.a,math.lerp(math.lerp(s.a,s.b,1f/3),Control(s.a,s.b),amount),math.lerp(math.lerp(s.a,s.b,2f/3),Control(s.b,s.a),amount),s.b);
      int n=math.max(4,(int)math.ceil(math.distance(s.a,s.b)*2));
      var samples=new List<(float w1,float w2,float gap,bool middle)>();
      float low=0,high=0;
      float cap=math.distance(s.a.xz,s.b.xz)*.15f/3f+.001f;
      for(int i=0;i<=n;i++){
        float t=(float)i/n;
        var p=MathUtils.Position(curve,t);
        var dir=math.normalizesafe((MathUtils.Position(curve,math.min(1f,t+.01f))-MathUtils.Position(curve,math.max(0,t-.01f))).xz);
        var side=new float3(-dir.y,0,dir.x);
        for(int j=-1;j<=1;j++){
          float gap=p.y-Snap(p+j*side).y;
          if(!math.isfinite(gap))throw new Exception("Missing path height");
          samples.Add((3*t*(1-t)*(1-t),3*t*t*(1-t),gap,j==0));
        }
      }
      // Fit interior vertical handles only. Keep the shared nodes and path footprint fixed.
      float worst=float.PositiveInfinity,db=0,dc=0,center=0;
      for(int i=-16;i<=16;i++)for(int j=-16;j<=16;j++){
        float u=i*.025f,v=j*.025f;
        if(math.abs(curve.b.y+u-curve.a.y)>cap||math.abs(curve.c.y+v-curve.b.y-u)>cap||math.abs(curve.d.y-curve.c.y-v)>cap)continue;
        float lo=0,hi=0,mid=0;
        foreach(var row in samples){
          float error=row.gap+row.w1*u+row.w2*v;
          if(row.middle)mid=math.max(mid,math.abs(error));
          lo=math.min(lo,error);hi=math.max(hi,error);
        }
        float loss=math.max(-lo,hi)+.2f*mid+.01f*(math.abs(u)+math.abs(v));
        if(loss<worst){worst=loss;low=lo;high=hi;db=u;dc=v;center=mid;}
      }
      if(!math.isfinite(worst))throw new Exception("Invalid path profile");
      curve.b.y+=db;curve.c.y+=dc;
      if(blend>0&&(low<-.25f||high>.25f))continue;
      Log($"PROFILE center={center:F3} b={db:F3} c={dc:F3}");
      Log($"FIT {s.a} {s.b} min={low:F3} max={high:F3}");
      if(low<-.25f||high>.25f){
        Log($"REJECT shoulder low={low:F3} high={high:F3} center={center:F3}");
        throw new Exception("Paving would be buried or suspended. Choose another approach.");
      }
      fittedWalks.Add(curve);break;}
    }
  }
  public void Begin(Design d,JArray snapshot){
   Inspect(d,snapshot);
   if(ReservePlan)StartPlanting();else StartPaths();
  }
  internal void Inspect(Design d,JArray snapshot){
   buildFrame=World.GetExistingSystemManaged<SimulationSystem>().frameIndex;
   using(var nodes=ListOf(typeof(Game.Net.Node)))foreach(var n in nodes)priorNodes.Add(n);
   construction=d;survey=snapshot;Log("BEGIN "+d.summary);
   CheckCap();pad=Snap(V(d.plan["pads"][0]));
   gates=new float3[d.plan["gates"].Count()];
   if(gates.Length<1||gates.Length>2)throw new Exception("Choose one or two gates");
   for(int i=0;i<gates.Length;i++)gates[i]=Snap(V(d.plan["gates"][i]["at"]));
   var lines=d.plan["paths"];
   // Preserve the exact junction and gate vertices. Collapse collinear survey steps.
   var points=new List<float3>();var adj=new List<HashSet<int>>();
   int Key(float3 p){int j=points.FindIndex(v=>math.distance(v.xz,p.xz)<.02f);if(j>=0)return j;points.Add(Snap(p));adj.Add(new HashSet<int>());return points.Count-1;}
   foreach(var course in d.courses){int i=Key(course.m_Curve.a),j=Key(course.m_Curve.d);adj[i].Add(j);adj[j].Add(i);}
   bool again=true;
   while(again){again=false;for(int j=0;j<points.Count;j++){
    if(adj[j].Count!=2)continue;
    int a=adj[j].First(),b=adj[j].Last();
    var delta=points[b].xz-points[a].xz;float len=math.length(delta);
    if(len<.01f)continue;
    if(len>10||gates.Any(g=>math.distance(g.xz,points[j].xz)<.1f))continue;
    var p=points[j].xz-points[a].xz;float t=math.dot(p,delta)/(len*len);
    if(t<0||t>1||math.length(p-delta*t)>.025f||math.abs(points[j].y-math.lerp(points[a].y,points[b].y,t))>.09f)continue;
    adj[a].Remove(j);adj[b].Remove(j);adj[j].Clear();adj[a].Add(b);adj[b].Add(a);again=true;
   }}
   for(int i=0;i<points.Count;i++)foreach(var j in adj[i])if(i<j)sections.Add((Snap(points[i]),Snap(points[j])));
   FitWalks();internalCount=sections.Count;
   for(int k=0;k<gates.Length;k++){
     var gate=gates[k];
     var parts=sections.Where(x=>math.distance(x.a,gate)<.1f||math.distance(x.b,gate)<.1f).ToArray();
     if(parts.Length!=1)throw new Exception("An opening must meet exactly one trail end. Try another entrance.");
     outward[k]=math.normalize(gate.xz-(math.distance(parts[0].a,gate)<.1f?parts[0].b:parts[0].a).xz);
   }
   pathPrefab=Lookup<PrefabBase>("Pavement Path");
   if(!Has<PathwayData>(pathPrefab))throw new Exception("Path unavailable");
   using var paths=ListOf(typeof(Edge),typeof(SL),typeof(PrefabRef));
   foreach(var e in paths)existing.Add(e);
   Log("SECTIONS "+sections.Count);
   foreach(var l in sections)Log($"PLAN {l.a} {l.b}");
   if(gates.Length==2){
     bool custom=(bool?)d.plan["draft"]?["customPair"]==true;
     if(math.distance(gates[0].xz,gates[1].xz)<(custom?40f:60f))throw new Exception("Openings too close");
     float2 Face(int index){
       var p=d.plan["gates"][index]["face"];
       if(p==null)throw new Exception("Refresh the entrance survey");
       var normal=new float2((float)p[0],(float)p[1]);
       if(!math.all(math.isfinite(normal))||math.abs(math.length(normal)-1f)>.01f||math.dot(normal,outward[index])<.7f)
         throw new Exception("Gate facing changed");
       return normal;
     }
     if(math.dot(Face(0),Face(1))>=.7071057f&&!custom)throw new Exception("Select another side or custom spacing");
   }
   // Use only the actual opening spans selected on the recorded grading rails.
   float2 Absolute(JToken point)=>new float2((float)point[0]+(float)d.plan["origin"][0],(float)point[1]+(float)d.plan["origin"][1]);
   var spans=d.plan["openings"].Select(x=>(Absolute(x["from"])+Absolute(x["to"]))*0.5f).ToArray();
   var countByGate=new int[gates.Length];var rows=survey[2][2];
   for(int i=0;i<rows.Count();i++){
    var row=rows[i];if((int)row[0]!=11)continue;
    var e=new Entity{Index=(int)row[1],Version=(int)row[4]};i+=3;
    if(!Live(e)||!Has<Curve>(e))throw new Exception("Rail changed");
    var c=Get<Curve>(e).m_Bezier;originalFence.Add(e,c);
    for(int k=0;k<gates.Length;k++)if(MathUtils.Distance(c.xz,gates[k].xz,out float t)<1.45f&&spans.Any(mid=>math.distance(mid,gates[k].xz)<2.1f&&MathUtils.Distance(c.xz,mid,out float u)<.10f)){countByGate[k]++;cut.Add(e);Log($"GAP {k} panel={e}");break;}
   }
   if(countByGate.Any(n=>n==0)||countByGate.Any(n=>n>8))throw new Exception("The surveyed opening does not match the live fence panels. Try another entrance.");
   tools=World.GetExistingSystemManaged<Game.Tools.ToolSystem>();tool=World.GetExistingSystemManaged<BuildToolSystem>();old=tools.activeTool;
   if(!(old is Game.Tools.DefaultToolSystem))throw new Exception("Close the active city tool before building the park.");
   foreach(var g in gates){
     var chosen=cut.Where(e=>MathUtils.Distance(originalFence[e].xz,g.xz,out float t)<2.05f).ToList();
     var chain=new List<Bezier4x3>();
     while(chosen.Count>0){
       int i=chosen.FindIndex(e=>{
         var b=originalFence[e];
         if(chain.Count==0)return MathUtils.Distance(b.xz,g.xz,out float t)<.1f;
         return chain.Any(a=>math.min(math.min(math.distance(a.a.xz,b.a.xz),math.distance(a.d.xz,b.a.xz)),math.min(math.distance(a.a.xz,b.d.xz),math.distance(a.d.xz,b.d.xz)))<.05f);
       });
       if(i<0)throw new Exception("Separated fence opening");
       chain.Add(originalFence[chosen[i]]);chosen.RemoveAt(i);
     }
   }
   AuditFence("before");
   PreparePalette();
  }
  float clockAfterPaths;
  void StartPaths(){
   var pathSim=World.GetExistingSystemManaged<SimulationSystem>();
   clockAfterPaths=pathSim.selectedSpeed;
   pathSim.selectedSpeed=0;
   if(pathSim.selectedSpeed!=0)throw new Exception("Could not pause for path placement.");
   Progress="Preparing "+sections.Count+" internal path sections";Log("PHASE paths");frames=0;
   pathDefaults=Get<NetGeometryData>(pathPrefab);var data=pathDefaults;
   Log("GEOMETRY "+data.m_Flags);
   data.m_Flags &= ~(Game.Net.GeometryFlags.FlattenTerrain);
   Put(pathPrefab,data);trialGeometry=true;
   tools.activeTool=tool;stage=1;
  }
  public void Advance(){
   if(dead||stage==0)return;
   try{
    if(stage==3&&resumed){
      if(++frames%180==0&&frames<720&&Allowed())CheckRender(false);if(frames%20==0&&frames<18000&&Allowed())CheckSelection();
      return;
    }
    if((stage==3||stage==8)&&frames%15==0&&Allowed())Reveal();
    if(!Allowed())throw new Exception("The city is no longer active");
    var buildSimulation=World.GetExistingSystemManaged<SimulationSystem>();
    if(trialGeometry&&buildSimulation.selectedSpeed!=0){
      buildSimulation.selectedSpeed=0f;
      LANDFILLLIFECYCLE.Mod.log.Warn($"PARK_REPAUSE start={buildFrame} current={buildSimulation.frameIndex}");
      if(buildSimulation.selectedSpeed!=0||buildSimulation.frameIndex!=buildFrame)
        throw new Exception("The simulation advanced during construction. Reload the pre-build save");
    }
    frames++;
    if(stage==8){
      if(frames%15!=0)return;
      CheckCap();
      if(cutCursor<cut.Count){
        gateCommitPending=true;OpenParkGates();gateCommitPending=false;cutCursor=cut.Count;
        Progress="Opening fence panels "+cutCursor+" / "+cut.Count;Log(Progress);return;
      }
      if(seatCursor<construction.plan["seats"].Count()){
        var s=construction.plan["seats"][seatCursor++];
        PlaceSeat(s);Progress="Installing benches "+seatCursor+" / "+construction.plan["seats"].Count();Log(Progress);return;
      }
      installed=true;stage=3;frames=0;Progress="Checking built park";Log($"PLACED park={park} pad={pad} seats={seats.Count} panels={cut.Count}");return;
    }
    if(stage==2&&step<0)throw new Exception("Companion placement failed");
    if(stage==7){if(frames>=10){if(ReservePlan&&!lighting)StartPaths();else AfterPathsAndPlants();}return;}
    if(stage==6){PlantStep();return;}
    if(stage==1){
     if(tools.activeTool!=tool&&frames<16)throw new Exception("Tool changed");
     if(frames==4&&!PreviewCleared("paths"))return;
     if(frames==4)foreach(var walk in fittedWalks)Course(walk.a,walk.d,walk);
     if(frames==10 || stage==1&&inspected&&frames>10&&frames%30==0){
      using var temp=ListTemp();int n=0,unexpected=0;
      foreach(var e in temp){
       var src=Get<Game.Tools.Temp>(e).m_Original;
       if(src==Entity.Null&&Get<PrefabRef>(e).m_Prefab==pathPrefab)n++;else {unexpected++; if(!inspected)DescribeTemp(e,"OTHER");}
      }
      if(!inspected){Inspect();Log($"PRECHECK n={n} other={unexpected} scoped={Scoped(temp)}");}
      bool ok=n==sections.Count&&unexpected==0&&tools.activeTool==tool&&Scoped(temp);
      inspected=false;
      Log($"TEMP n={n} expected={sections.Count} other={unexpected} allow={tool.AllowApply} commit={ok}");
      pathCommitPending=ok;
      tool.Requested=ok?Game.Tools.ApplyMode.Apply:Game.Tools.ApplyMode.Clear;
      if(!ok){Progress="Stopped / Native path check failed. Reload without saving";stage=-1;}else Progress="Applying connected paths";
     }
     if(frames==16)Release();
     if(frames==50){RestoreGeometry();CheckCap();AuditFence("paths");Bind();pathCommitPending=false;ApplyRating(default);if(clockAfterPaths>0){buildSimulation.selectedSpeed=clockAfterPaths;clockAfterPaths=0;}if(!ReservePlan)StartPlanting();else AfterPathsAndPlants();}
    }else if(stage<0){RestoreGeometry();Release();dead=true;}
    else if(stage==2&&step==5&&frames>16){
     if(!Live(park))throw new Exception("Missing companion");
     for(int i=0;i<(nearDoors?2+gates.Length:2);i++){
      var position=i<2?At(i==0?.4f:.6f):DoorInside(i-2);
      Log($"DEST {i} position={position}");
      var e=Make(spawnPrefab,position);Put(e,new Owner(park));
      M.GetBuffer<O>(park).Add(new O{m_SubObject=e});
     }
     stage=8;frames=0;Progress="Creating perimeter openings";
    }else if(stage==3){ObserveTrial();}
   }catch(Exception ex){StopJob(ex);}
  }
  void PlaceSeat(JToken s){
       Ground();var a=Snap(V(s));var bench=Make(construction.bench,a);var tr=Get<T>(bench);
       float near=99;float3 dir=default;
       foreach(var l in loopLanes){var b=Get<Curve>(l).m_Bezier;float x=MathUtils.Distance(b.xz,a.xz,out float t);if(x<near){near=x;dir=MathUtils.Position(b,t)-a;}}
       dir.y=0;tr.m_Rotation=quaternion.LookRotationSafe(dir,new float3(0,1,0));Put(bench,tr);seats.Add(bench);ownSeats[bench]=(construction.bench,a);
  }
  NativeArray<Entity> ListTemp(){
    using var q=M.CreateEntityQuery(typeof(Game.Tools.Temp),typeof(Edge),typeof(PrefabRef));return q.ToEntityArray(Allocator.Temp);
  }

  string Asset(Entity e){
    return Has<PrefabRef>(e)&&ps.TryGetPrefab<PrefabBase>(Get<PrefabRef>(e).m_Prefab,out var p)?p.name:"-";
  }
  void DescribeTemp(Entity e,string tag){
   var src=Has<Game.Tools.Temp>(e)?Get<Game.Tools.Temp>(e):default;
   var pos=Has<Curve>(e)?Get<Curve>(e).m_Bezier.a:Has<T>(e)?Get<T>(e).m_Position:default;
   var owner=Has<Owner>(e)?Get<Owner>(e).m_Owner:Entity.Null;
   Log($"{tag} {e} {Asset(e)} p={pos} src={src.m_Original} {Asset(src.m_Original)} flags={src.m_Flags} owner={owner} error={Has<Game.Tools.Error>(e)}");
  }
  void Inspect(){
    using var q=M.CreateEntityQuery(typeof(Game.Tools.Temp));
    using var a=q.ToEntityArray(Allocator.Temp);
    foreach(var e in a)if(Has<Game.Tools.Error>(e)||Has<Game.Tools.Override>(e)||Has<Game.Tools.Warning>(e))DescribeTemp(e,"VERDICT");
    using var icons=M.CreateEntityQuery(typeof(Game.Notifications.Icon),typeof(PrefabRef),typeof(Owner));
    using var list=icons.ToEntityArray(Allocator.Temp);
    foreach(var e in list){
     var p=Get<PrefabRef>(e).m_Prefab;var o=Get<Owner>(e).m_Owner;
     if(Has<ToolErrorData>(p)&&Has<Game.Tools.Temp>(o))Log($"ICON {o} {Get<ToolErrorData>(p).m_Error}");
    }
    Log($"CHECK allow={tool.AllowApply} deleted={tool.OriginalDeleted} count={a.Length}");
  }
  // Private overlay trial only, after reviewing native errors. Allow only the
  // requested path edges and non-destructive secondary previews on existing networks.
  bool Scoped(NativeArray<Entity> temp){
    if(tool.OriginalDeleted)return false;
    var planned=new HashSet<Entity>();

    var roads=new HashSet<Entity>();var replacements=new HashSet<Entity>();
    foreach(var e in temp){
     var s=Get<Game.Tools.Temp>(e);
     var p=Get<PrefabRef>(e).m_Prefab;
     if(Has<RoadData>(p))return false;
     if(s.m_Original!=Entity.Null||p!=pathPrefab||!Has<Curve>(e)||(s.m_Flags&Game.Tools.TempFlags.Delete)!=0)return false;
     var c=Get<Curve>(e).m_Bezier;
     if(!sections.Any(v=>math.distance(c.a.xz,v.a.xz)<1&&math.distance(c.d.xz,v.b.xz)<1))return false;
     planned.Add(e);
    }
    using var q=M.CreateEntityQuery(typeof(Game.Tools.Temp));
    using var list=q.ToEntityArray(Allocator.Temp);
    foreach(var e in list){
     var t=Get<Game.Tools.Temp>(e);
     if(t.m_Original!=Entity.Null&&!roads.Contains(t.m_Original)&&!roads.Any(r=>Get<Edge>(r).m_Start==t.m_Original||Get<Edge>(r).m_End==t.m_Original||(Has<Owner>(t.m_Original)&&Get<Owner>(t.m_Original).m_Owner==r))&&((t.m_Flags&Game.Tools.TempFlags.Delete)!=0||Has<Game.Tools.Override>(e)))return false;
     if(Has<Game.Tools.Error>(e)&&!planned.Contains(e)&&!(Has<Node>(e)&&t.m_Original==Entity.Null)&&!Has<Owner>(e))return false;
    }
    return true;
  }
  void Bind(){
   var remaining=fittedWalks.ToList();
   using var paths=ListOf(typeof(Edge),typeof(SL),typeof(PrefabRef));float nearest=999;
   foreach(var e in paths){
    if(existing.Contains(e)||Get<PrefabRef>(e).m_Prefab!=pathPrefab)continue;
    var ed=Get<Edge>(e);
    var actual=Get<Curve>(e).m_Bezier;
    bool Near(float3 a,float3 b)=>math.distance(a.xz,b.xz)<.5f;
    int matchIndex=remaining.FindIndex(w=>Near(w.a,actual.a)&&Near(w.d,actual.d)||Near(w.d,actual.a)&&Near(w.a,actual.d));
    if(matchIndex<0)throw new Exception("Unexpected new path outside the design");
    remaining.RemoveAt(matchIndex);
    ownedPaths.Add(e);builtPaths[e]=(ed,Get<Curve>(e));
    foreach(var link in M.GetBuffer<SL>(e)){
     var l=link.m_SubLane;
     if(!Has<P>(l)||!Has<Curve>(l))continue;
     var c=Get<Curve>(l);loopLanes.Add(l);
     float low=999,high=-999;
     for(int sample=0;sample<=32;sample++){
       var point=MathUtils.Position(c.m_Bezier,sample/32f);
       float dy=point.y-Snap(point).y;
       low=math.min(low,dy);high=math.max(high,dy);
     }
     Log($"HEIGHT {e} low={low:F3} high={high:F3} b={c.m_Bezier.b} c={c.m_Bezier.c}");
     var mid=MathUtils.Position(c.m_Bezier,.5f);
     var match=sections.Select((p,index)=>(index,d:MathUtils.Distance(new Line2.Segment(p.a.xz,p.b.xz),mid.xz,out float _))).OrderBy(v=>v.d).First();
     if(match.index>=internalCount)external.Add(l);
     float dist=math.distance(MathUtils.Position(c.m_Bezier,.5f),pad);
     if(dist<nearest&&c.m_Length>=12){edge=e;lane=l;curve=c;nearest=dist;}
     Log($"LANE {e} {l} {c.m_Bezier.a} {c.m_Bezier.d} nodes={ed.m_Start},{ed.m_End}");
    }
   }
   Log($"BIND edges={ownedPaths.Count} lanes={loopLanes.Count} destination={lane} distance={nearest}");
   if(nearest>40||ownedPaths.Count!=sections.Count)throw new Exception("Native geometry mismatch");
  }
  Dictionary<Entity,int> passed=new Dictionary<Entity,int>();
  HashSet<Entity> walked=new HashSet<Entity>();
  HashSet<Entity> approach=new HashSet<Entity>();
  void ObserveTrial(){
    tick++;if(frames<25)return;
    if(frames==25||frames%500==0){
     spawns=M.GetBuffer<SpawnLocationElement>(park).ToNativeArray(Allocator.Temp).ToArray().Select(m=>m.m_SpawnLocation).ToArray();CheckCap();
     Demand();
     Log($"HEALTH park={Live(park)} provider={Has<Game.Buildings.LeisureProvider>(park)} hidden={Has<Hidden>(park)} retired={cut.Count(e=>!Live(e))} native={M.GetBuffer<SpawnLocationElement>(park).Length} benches={links.Count} plants={made.Count(e=>Live(e)&&!Has<Hidden>(e))} trips={passed.Count} walks={walked.Count} arrivals={entered.Count}");
     foreach(var e in spawns)if(Has<S>(e))Log($"MARKER {e} lane={Get<S>(e).m_ConnectedLane1} t={Get<S>(e).m_CurvePosition1}");
    }
    
    if(frames>=80&&(frames-80)%30==0){
      CheckCap();
      if(frames>80){CheckPlantCopies();Reveal(true);}
      int active=made.Count(e=>Live(e)&&!Has<Hidden>(e));
      int overridden=made.Count(e=>Live(e)&&Has<Game.Common.Overridden>(e));
      Log($"OBJECTS liveWithoutHidden={active} overridden={overridden} planned={made.Count} visibility=unverified");
      bool ok=SyncMasks(true)==made.Count+seats.Count&&active==made.Count&&overridden==0&&links.Count==seats.Count&&ownedPaths.Count==sections.Count&&Live(park)&&Has<Game.Buildings.LeisureProvider>(park)&&cut.All(e=>!Live(e))&&ownedPaths.All(Live)&&seats.All(Live);
      if(!ok&&made.All(Live)&&seats.All(Live)&&ownedPaths.All(Live)&&Live(park)){
        int hidden=made.Concat(seats).Count(e=>Has<Hidden>(e));
        if(frames==80)LANDFILLLIFECYCLE.Mod.log.Info($"PARK_VERIFY waiting hidden={hidden} active={active}/{made.Count} linked={links.Count}");
        if(ParkSafety.WaitForVerification(frames,hidden)){
          Progress=hidden>0?"Move the pointer off the park. Waiting for selection to clear.":"Rechecking park objects and connections";
          return;
        }
      }
      Progress=(ok?"Placed (visibility unchecked)":"Incomplete")+" / "+ownedPaths.Count+" paths / "+active+" of "+made.Count+" live objects / "+overridden+" overridden / "+seats.Count+" benches / "+links.Count+" linked / public access required";
      CheckRender(false);Log($"SEATS visibleEligible={seats.Count(e=>Live(e)&&!Has<Hidden>(e)&&!Has<Overridden>(e))}");AuditFence("after");LANDFILLLIFECYCLE.Mod.log.Info($"PARK_FINAL template={(ReservePlan?1:0)} lights={lampCount} {Progress}");
      if(!ok)foreach(var entry in made.Select((e,i)=>(e,i)).Where(x=>!Live(x.e)||Has<Hidden>(x.e)).Take(5))
        LANDFILLLIFECYCLE.Mod.log.Warn($"PARK_MISSING {Kind(entry.i)} {entry.e} live={Live(entry.e)}");
      passedChecks=ok;resumed=true;
    }
    var f=World.GetExistingSystemManaged<SimulationSystem>().frameIndex;
    
    Scan(f);if(frames==26||frames%50==0&&!resumed||frames%500==0||frames==350)RateLive();if(frames%500==0)Log($"FRAME {f} links={links.Count}");
    using var people=humans.ToEntityArray(Allocator.Temp);
    foreach(var h in people){
     Entity c=Get<R>(h).m_Citizen;var pos=Get<T>(h).m_Position;
     if(math.distance(pad.xz,pos.xz)>600&&gates.All(g=>math.distance(pos.xz,g.xz)>500))continue;
     Watch(h,c,f);
     var l=Get<HumanCurrentLane>(h).m_Lane;
     bool aim=Has<Game.Common.Target>(h)&&Get<Game.Common.Target>(h).m_Target==park;
     if(aim&&seen.Add(h))Log($"AIM {c} {h} frame={f}");
     if(aim&&external.Contains(l)&&approach.Add(h))Log($"APPROACH human={h} citizen={c} frame={f} lane={l} pos={pos}");
     if(!loopLanes.Contains(l)&&!gates.Any(g=>math.distance(g.xz,pos.xz)<3))continue;
     for(int i=0;i<gates.Length;i++)if(math.distance(pos.xz,gates[i].xz)<3&&!passed.ContainsKey(h)){
      passed[h]=i;Log($"GATE id={i} human={h} citizen={c} aim={aim} frame={f} pos={pos}");
     }
     if(passed.TryGetValue(h,out int gate)&&loopLanes.Contains(l)&&!external.Contains(l)&&math.distance(pos.xz,gates[gate].xz)>10&&walked.Add(h))Log($"INSIDE id={gate} human={h} citizen={c} aim={aim} frame={f}");
    }
  }
 }
}




















