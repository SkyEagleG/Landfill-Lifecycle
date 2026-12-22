// Landfill Lifecycle park adaptation, modified 2026-12-21. See NOTICE.md and LICENSE.
using System;
using System.Linq;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;
using Colossal.Mathematics;
using Game.Net;
using Game.Prefabs;
using C=Game.Citizens;
using B=Game.Buildings;
namespace LandfillParks514 {
 internal sealed partial class Site {
  float3 DoorInside(int index){
   var g=gates[index];
   var candidates=loopLanes.Where(l=>!external.Contains(l)).SelectMany(l=>{
     var curve=Get<Curve>(l).m_Bezier;
     return new[]{.25f,.5f,.75f}.Select(t=>MathUtils.Position(curve,t));
   }).Where(p=>math.distance(p,g)>=16&&math.distance(p,g)<80&&math.dot(g.xz-p.xz,outward[index])>4)
     .OrderBy(p=>math.abs(math.distance(p,g)-32)).ToList();
   if(candidates.Count==0)throw new Exception("No nearby interior lane");
   return candidates[0];
  }
  HashSet<Entity> choices=new HashSet<Entity>();
  void Demand(){
    using var leisure=ListOf(typeof(C.Citizen),typeof(C.Leisure));
    int picked=0,other=0;
    foreach(var c in leisure){
      var dest=Get<C.Leisure>(c).m_TargetAgent;
      if(dest!=park){if(dest!=Entity.Null&&Has<B.LeisureProvider>(dest))other++;continue;}
      picked++;if(choices.Add(c))Log($"CHOICE citizen={c}");
    }
    var p=Get<PrefabRef>(park).m_Prefab;
    Log($"DEMAND leisure={leisure.Length} picked={picked} competing={other} choices={choices.Count} flags={Get<B.Building>(park).m_Flags} leisureData={Has<LeisureProviderData>(p)} profile={Has<LeisureProfileData>(p)} externalLanes={external.Count}");
  }
 }
}
