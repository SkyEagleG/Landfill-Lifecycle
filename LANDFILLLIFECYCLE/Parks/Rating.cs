// Landfill Lifecycle park adaptation, modified 2026-12-21. See NOTICE.md and LICENSE.
using System;
using System.Linq;
using Game.Prefabs;
using Game.Net;
using Unity.Entities;
using S=Game.Objects.SpawnLocation;
using Newtonsoft.Json.Linq;
namespace LandfillParks514 {
 internal sealed partial class Site {
  int lastA=-1,lastL=-1;
  bool actualFixture;
  internal static string Estimate(JObject plan){
    var items=plan["items"];
    var x=new ParkProgress{Kind=(int)plan["kind"],Wide=(int)plan["width"]>=4,Paths=(bool)plan["ready"],Gates=plan["gates"].Count(),Seats=plan["seats"].Count(),
       Trees=items.Count(v=>(string)v[1]=="sapling"),Fixtures=items.Count(v=>(string)v[1]=="fixture")};
    x.Shrubs=items.Count()-x.Trees-x.Fixtures-items.Count(v=>(string)v[1]=="light");
    var first=x.Rate();x.Adults=x.Trees;var mature=x.Rate();
    return $"Estimated attractiveness {first.attraction} to {mature.attraction}, leisure {first.leisure} to {mature.leisure} at opening and maturity.";
  }
  void ApplyRating(ParkProgress x){
    var score=x.Rate();
    if(lastA==score.attraction&&lastL==score.leisure)return;
    if(prefab==Entity.Null||!ps.TryGetPrefab<BuildingPrefab>(prefab,out var copy)||copy.name!="LandfillParks514_v18_"+layout.Key)throw new Exception("Expected private park definition");
    using var providers=ListOf(typeof(Game.Buildings.Building),typeof(PrefabRef));
    foreach(var e in providers)if(e!=park&&Get<PrefabRef>(e).m_Prefab==prefab)throw new Exception("Shared template cannot be scored per park");
    if(!Has<AttractionData>(prefab)||!Has<LeisureProfileData>(prefab))throw new Exception("Private park is missing a rating component");
    var a=Get<AttractionData>(prefab);a.m_Attractiveness=score.attraction;Put(prefab,a);
    var l=Get<LeisureProfileData>(prefab);l.m_LeisurePoints=score.leisure;Put(prefab,l);
    if(Live(park)&&Has<Game.Buildings.AttractivenessProvider>(park)){
       var p=Get<Game.Buildings.AttractivenessProvider>(park);
       p.m_Attractiveness=score.attraction;Put(park,p);
    }
    lastA=score.attraction;lastL=score.leisure;
    Log($"RATING kind={x.Kind} gates={x.Gates} trees={x.Trees} mature={x.Adults} shrubs={x.Shrubs} seats={x.Seats} features={x.Fixtures} attraction={lastA} leisure={lastL}");
  }
  void RateLive(){
    bool Connected(Entity e)=>Live(e)&&Has<S>(e)&&Live(Get<S>(e).m_ConnectedLane1)&&loopLanes.Contains(Get<S>(e).m_ConnectedLane1);
    var x=new ParkProgress{Kind=(int)construction.plan["kind"],Wide=(int)construction.plan["width"]>=4,
       Gates=cut.All(e=>!Live(e))&&external.Any(Live)?gates.Length:0,
       Seats=seats.Count(e=>links.Contains(e)&&Connected(e)),Paths=Live(park)&&ownedPaths.Count==sections.Count&&ownedPaths.All(Live)&&spawns.Any(Connected)};
    for(int i=0;i<made.Count;i++){
      var e=made[i];if(!Live(e)||Has<Game.Tools.Hidden>(e))continue;
      string type=(string)construction.plan["items"][i][1];
      if(type=="fixture"){if(actualFixture)x.Fixtures++;continue;}
      if(type=="light")continue;
      if(type!="sapling"){x.Shrubs++;continue;}
      if(!Has<Game.Objects.Tree>(e))continue;
      var state=Get<Game.Objects.Tree>(e).m_State;
      if(state==Game.Objects.TreeState.Adult||state==Game.Objects.TreeState.Elderly){x.Trees++;x.Adults++;}
      else if(state==Game.Objects.TreeState.Teen)x.Trees++;
    }
    if(frames==350 || frames%5000==0){
      var types=made.Select((e,i)=>(e,i)).Where(z=>(string)construction.plan["items"][z.i][1]=="sapling")
         .GroupBy(z=>!Live(z.e)?"gone":!Has<Game.Objects.Tree>(z.e)?"missing":Get<Game.Objects.Tree>(z.e).m_State.ToString());
      foreach(var g in types)Log($"TREE_CHECK state={g.Key} count={g.Count()}");
    }
    if(frames==500){
      try {
        using var lanes=ListOf(typeof(Game.Net.Lane),typeof(Game.Net.PedestrianLane),typeof(Game.Net.Curve));
        var groups=new System.Collections.Generic.Dictionary<Game.Pathfind.PathNode,int>();
        var sets=new System.Collections.Generic.List<int>();
        int RootNode(int a){while(sets[a]!=a)a=sets[a];return a;}
        int Key(Game.Pathfind.PathNode v){
          if(!groups.TryGetValue(v,out int n)){n=sets.Count;groups[v]=n;sets.Add(n);}
          return RootNode(n);
        }
        foreach(var e in lanes){
          if(!Live(e))continue;
          var l=Get<Game.Net.Lane>(e);
          int a=Key(l.m_StartNode),b=Key(l.m_EndNode);sets[a]=b;
        }
        var roots=loopLanes.Where(Live).Select(e=>Key(Get<Game.Net.Lane>(e).m_StartNode)).Distinct().ToArray();
        float max=0;int count=0;
        foreach(var e in lanes){
          if(!Live(e))continue;
          var l=Get<Game.Net.Lane>(e);if(!roots.Contains(Key(l.m_StartNode)))continue;
          max=Unity.Mathematics.math.max(max,Unity.Mathematics.math.distance(pad,Get<Game.Net.Curve>(e).m_Bezier.a));count++;
          if(loopLanes.Contains(e))Log($"FOOT lane={e} flags={Get<Game.Net.PedestrianLane>(e).m_Flags} group={Key(l.m_StartNode)}");
        }
        Log($"FOOTPRINT endpointsOnly components={roots.Length} lanes={count} all={lanes.Length} reach={max}");
      }catch(Exception err){Log("Footprint skipped "+err.Message);}
    }
    ApplyRating(x);
  }
 }
}



