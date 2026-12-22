// Landfill Lifecycle park adaptation, modified 2026-12-21. See NOTICE.md and LICENSE.
using System;
using System.Linq;
using System.Collections.Generic;
using Unity.Mathematics;
using Unity.Entities;
using Newtonsoft.Json.Linq;
using Game.Simulation;
using Game.Prefabs;
namespace LandfillParks514 {
 public partial class Probe {
  readonly Dictionary<string,Site.Design> drafts=new Dictionary<string,Site.Design>();
  internal string CheckDesign(JObject plan,JArray scene,bool replacing=false){
    int kind=(int)plan["kind"],mode=(int)plan["mode"];
    if(kind<0||kind>1||mode<0||mode>1||(string)plan["site"]!=(string)scene[0]||(int)plan["revision"]!=(int)scene[2][0])
      throw new Exception("Invalid design key");
    if(mode==0)validated[kind]=null;
    var def=definitions[slot>0?slot:kind+1];
    if(!def.registered)throw new Exception("Park prefab not registered");
    var design=def.PrepareDesign(plan,scene,replacing?trial:null);
    if(mode==0 && (bool)plan["ready"] && design.connected && design.allowed && plan["gates"].Count()>=1 && plan["gates"].Count()<=2 && plan["pads"].Any() && plan["seats"].Count()<=6) { validated[kind]=design;snapshots[kind]=scene; }
    if(mode==0&&validated[kind]==null)LANDFILLLIFECYCLE.Mod.log.Warn("PARK_CHECK "+design.summary);
    drafts[(string)scene[0]+"/"+kind+"/"+mode]=design;
    return design.summary+" "+Site.Estimate(plan);
  }
 }
 internal sealed partial class Site {
   internal class Design {
    internal bool allowed,connected;internal JObject plan;
    internal Entity park,marker,bench;
    internal string summary;
    internal List<Game.Tools.NetCourse> courses=new List<Game.Tools.NetCourse>();
   }
   internal Design PrepareDesign(JObject plan,JArray scene,Site previous=null){
    var draft=new Design{plan=plan,park=prefab,marker=spawnPrefab,bench=Lookup<ObjectPrefab>("GardenBench01")};
    var study=scene[2];var grid=study[1];int mode=(int)plan["mode"];
    var cells=new Dictionary<int2,int>();int i=0;
    foreach(var c in study[3])cells.Add(new int2((int)c[0],(int)c[1]),i++);
    // Preflight against the original survey, then repeat on live ground after removal.
    bool overlay=previous!=null&&previous.FromArchive&&mode==0;
    if(overlay)scene[3]=previous.CheckParkOverlay().DeepClone();
    var terrain=World.GetExistingSystemManaged<TerrainSystem>().GetHeightData(true);
    int rails=MissingRails(study[2],previous),border=0;var lines=new List<float3[]>();int missing=0,changed=0,steep=0,blocked=0;
    float sx=(float)grid[0],sy=(float)grid[1],sz=(float)grid[2],ox=(float)grid[3],oz=(float)grid[4],oy=(float)grid[5];
    float3 Point(JToken v){
       if(v[1].Type==JTokenType.Null)throw new Exception("Outside surveyed ground");
       var a=new float3((float)v[0],(float)v[1],(float)v[2]);
       if(!math.all(math.isfinite(a)))throw new Exception("Bad coordinate");
       return a;
    }
    
    float Height(float3 pos,bool gate,bool reset=true){
       var key=new int2((int)math.floor((pos.x+ox)*sx+.5f),(int)math.floor((pos.z+oz)*sz+.5f));
       if(!cells.TryGetValue(key,out int idx)){missing++;return pos.y;}
       var c=study[3][idx];int baseH=(int)c[2],top=mode==0?baseH:(int)scene[4][5][idx];
       if(top<baseH||top<(int)c[6]||((int)c[3]!=0&&top!=baseH))throw new Exception("Invalid cap");
       if((int)c[3]==512){if(!gate)border++;}else if((int)c[3]!=0)blocked++;
       // Footprint checks remain per cell. Grade is measured on the actual terrain between path nodes.
       var center=new float3(key.x/sx-ox,0,key.y/sz-oz);
       float h=overlay?(int)scene[3][idx]/sy-oy:TerrainUtils.SampleHeight(ref terrain,center);
       if(math.abs((h+oy)*sy-baseH)>2.5f)changed++;
       return top/sy-oy;
    }
    float Grade(float3 p){
      if(!overlay)return TerrainUtils.SampleHeight(ref terrain,p);
      var xy=(p.xz+new float2(ox,oz))*new float2(sx,sz);
      var start=(int2)math.floor(xy);var f=math.frac(xy);
      float Sample(int x,int z){
        // At the survey edge an interpolation corner can be outside the cap.
        // Use live ground for that corner only. Height still checks the path footprint.
        var corner=start+new int2(x,z);
        if(!cells.TryGetValue(corner,out var index))
          return TerrainUtils.SampleHeight(ref terrain,new float3(corner.x/sx-ox,0,corner.y/sz-oz));
        return (int)scene[3][index]/sy-oy;
      }
      return math.lerp(math.lerp(Sample(0,0),Sample(1,0),f.x),math.lerp(Sample(0,1),Sample(1,1),f.x),f.y);
    }
    var gates=new List<float3>();foreach(var g in plan["gates"])gates.Add(Point(g["at"]));
    foreach(var l in plan["paths"]){
      lines.Add(l.Select(Point).ToArray());float3 prev=default;bool first=true;
      foreach(var v in l){
        var p=Point(v);
        if(!first){
          float len=math.distance(prev.xz,p.xz);
          if(len<.01f)continue;
          if(math.abs(Grade(p)-Grade(prev))>len*((int)plan["width"]==4?.05f:.15f)+.002f)steep++;
          if(len>4096)throw new Exception("Outside footprint");
          int n=(int)math.ceil(len);
          for(int j=0;j<=n;j++){
            var a=math.lerp(prev,p,(float)j/n);
            Height(a,gates.Exists(g=>math.distance(g.xz,a.xz)<5),j==0);
            
            
          }
          
        }
        prev=p;first=false;
      }
    }
    foreach(var group in new[]{"pads","seats"})foreach(var p in plan[group])Height(Point(p),false);
    foreach(var item in plan["items"]) Height(Point(new JArray(item.Skip(2))),true);
    Network(draft,lines,gates);
    string kind=(int)plan["kind"]==0?"Meadow":"Reserve";
    draft.allowed=rails==0&&steep+missing+changed+blocked==0;draft.summary=$"{kind} mode={mode} linked={plan["ready"]} graph={draft.connected} missingRails={rails} borderSamples={border} gates={gates.Count} courses={draft.courses.Count} pads={plan["pads"].Count()} seats={plan["seats"].Count()} items={plan["items"].Count()} missing={missing} changed={changed} blocked={blocked} steep={steep} provider={draft.park} marker={draft.marker} bench={draft.bench} preview only";
    return draft;
   }
 }
}





