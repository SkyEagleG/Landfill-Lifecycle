// Landfill Lifecycle park adaptation, modified 2026-12-21. See NOTICE.md and LICENSE.
using Unity.Mathematics;
using Unity.Entities;
using Unity.Collections;
using Game.Net;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using System;
namespace LandfillParks514 {
 internal sealed partial class Site {
  // Compare actual live lane controls with the four recorded controls. Never assume
  // the original footprint still represents the replacement fence.
  internal int MissingRails(JToken records,Site previous=null){
   int i=0,missing=0;
   foreach(var r in records){
     if((int)r[0]!=11&&(int)r[0]!=12)continue;
     var e=new Entity{Index=(int)r[1],Version=(int)r[4]};
     Colossal.Mathematics.Bezier4x3 b;
     if(previous!=null&&previous.openings.TryGetValue(e,out var cutRail))b=cutRail.curve.m_Bezier;
     else if(previous!=null&&previous.changedRails.TryGetValue(e,out var edited))b=edited.curve.m_Bezier;
     else if(e.Index<0||!M.Exists(e)||!Has<Curve>(e)){missing++;i++;continue;}
     else b=Get<Curve>(e).m_Bezier;
     float3 p=i%4==0?b.a:i%4==1?b.b:i%4==2?b.c:b.d;
     if(math.distance(p.xz,new float2((float)r[2],(float)r[3]))>.05f)missing++;
     i++;
   }
   return i==0||i%4!=0?-1:missing;
  }
  // Split long trail segments at snapped approach anchors. Emit shared trunks once.
  internal void Network(Design d,List<float3[]> lines,List<float3> gates){
    var nodes=new List<float3>();
    int Id(float3 p){
      for(int j=0;j<nodes.Count;j++)if(math.distance(nodes[j].xz,p.xz)<.01f)return j;
      nodes.Add(p);return nodes.Count-1;
    }
    foreach(var line in lines)foreach(var p in line)Id(p);
    if(nodes.Count>3000)throw new Exception("Excessive path complexity");
    var edges=new HashSet<int2>();var connected=new HashSet<int>();
    foreach(var line in lines)for(int i=1;i<line.Length;i++){
      var a=line[i-1];var b=line[i];var v=b.xz-a.xz;
      if(math.length(v)<.01f)continue;
      var cuts=new List<(float t,int id)>{(0,Id(a)),(1,Id(b))};
      for(int k=0;k<nodes.Count;k++){
        var t=math.dot(nodes[k].xz-a.xz,v)/math.lengthsq(v);
        if(t>0&&t<1&&math.distance(nodes[k].xz,a.xz+t*v)<.005f)cuts.Add((t,k));
      }
      cuts.Sort();
      for(int j=1;j<cuts.Count;j++){
        int x=cuts[j-1].id,y=cuts[j].id;
        if(x==y||!edges.Add(new int2(math.min(x,y),math.max(x,y))))continue;
        d.courses.Add(DescribeCourse(nodes[x],nodes[y]));
      }
    }
    if(nodes.Count==0)return;
    connected.Add(0);int last;
    do{last=connected.Count;foreach(var e in edges){
      if(connected.Contains(e.x))connected.Add(e.y);
      if(connected.Contains(e.y))connected.Add(e.x);
    }}while(last!=connected.Count);
    d.connected=gates.Count>0&&connected.Count==nodes.Count&&gates.TrueForAll(g=>connected.Contains(Id(g)));
  }
 }
}

