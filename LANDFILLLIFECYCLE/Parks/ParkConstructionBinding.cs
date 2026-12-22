using System;
using System.Collections.Generic;
using System.Linq;
using Colossal.UI.Binding;
using Game;
using Game.Simulation;
using Unity.Collections;
using Unity.Mathematics;
using Unity.Entities;
using Newtonsoft.Json.Linq;

namespace LANDFILLLIFECYCLE {
 public partial class LandfillLifecycleUISystem {
  ValueBinding<string> m_ParkConstruction,m_ParkLifecycle,m_ParkInspection,m_ParkFeedback;
  string parkError, parkErrorKey,lastParkSite;
  LandfillParks514.Probe ParkBuilder => World.GetExistingSystemManaged<LandfillParks514.Probe>();
  ValueBinding<string> controlState,controlNote;
  string controlKey;
  ValueBinding<bool> networkEnabled;
  ValueBinding<int> networkSite;
  LandfillNetworkOverride Network => World.GetOrCreateSystemManaged<LandfillNetworkOverride>();
  void ParkAction(string key,string action){
    if(action=="networkOff"){Network.ResetOverride();controlNote.Update("");return;}
    try{
      var site=GetSelected();
      if(site==Entity.Null||key!=LandfillKey(site)||!m_Closure.IsLandfill(site))throw new Exception("Select the original landfill.");
      if(action=="network"){
        if(!Network.EnabledFor(site)&&(Mod.CurrentSettings?.EnableLandfillMaintenance!=true||ParkBuilder?.Busy==true))throw new Exception("Finish park work before enabling placement.");
        Network.Toggle(site);controlNote.Update("");return;
      }
      if(action=="undo"&&Mod.CurrentSettings?.EnableDevelopmentStateReset!=true)
         throw new Exception("Enable Development tools first.");
      if(!CanConstructPark(site,key))throw new Exception("Select a closed landfill with no other conversion in progress.");
      ParkBuilder.Identify(site,key);
      ParkBuilder.Control(key,action,()=>CanConstructPark(site,key)&&m_ConversionRequests.Count==0);
      controlNote.Update("");
    }catch(Exception ex){controlNote.Update(ex.Message);Mod.log.Warn("PARK_CONTROL "+ex.Message);}
  }
  void RegisterParkConstruction(){
    AddBinding(controlState=new ValueBinding<string>(Group,"parkControls",""));
    AddBinding(controlNote=new ValueBinding<string>(Group,"parkControlNote",""));
    AddBinding(networkSite=new ValueBinding<int>(Group,"networkSite",-1));
    AddBinding(networkEnabled=new ValueBinding<bool>(Group,"networkEnabled",false));
    AddBinding(new TriggerBinding<string,string>(Group,"parkAction",ParkAction));
    AddBinding(m_ParkInspection=new ValueBinding<string>(Group,"parkInspection",""));
    AddBinding(m_ParkFeedback=new ValueBinding<string>(Group,"parkFeedback",""));
    AddBinding(new TriggerBinding<string>(Group,"inspectSavedPark",json=>ProcessPark(json,true)));
    AddBinding(m_ParkLifecycle=new ValueBinding<string>(Group,"parkLifecycle",""));
    AddBinding(new TriggerBinding<string>(Group,"removeSavedPark",RemovePark));
    AddBinding(m_ParkConstruction=new ValueBinding<string>(Group,"parkConstruction",""));
    AddBinding(new TriggerBinding<string>(Group,"buildSavedPark",StartParkBuild));
  }
  bool CanConstructPark(Entity site,string key){
    var gm=Game.SceneFlow.GameManager.instance;
    return gm!=null && gm.gameMode==GameMode.Game&&!gm.isGameLoading&&
      site!=Entity.Null&&EntityManager.Exists(site)&&GetSelected()==site&&key==LandfillKey(site)&&
      !m_Surface.MaintenanceLocksWork&&m_Closure.IsLandfill(site)&&
      m_Closure.GetPhase(site)==LandfillLifecyclePhase.Closed&&
      EntityManager.HasComponent<LandfillPreparationProject>(site)&&
      !EntityManager.HasComponent<LandfillConversionWork>(site);
  }
  void PublishParkJob(Entity site,string key){
    var builder=ParkBuilder;
    builder?.Identify(site,key);
    m_ParkLifecycle.Update(builder?.Display(key)??"");
    if(controlKey!=key){controlKey=key;controlNote.Update("");}
    controlState.Update(builder?.Controls(key)??"");
    networkEnabled.Update(Network.EnabledFor(site));
    networkSite.Update(Network.ActiveSiteIndex);
    var job=builder?.SafetyMessage??(builder?.JobSite!=null&&builder.JobSite!=key?"Finish the current park operation at its original site.":builder?.RestoredPark==true?"Saved park • read-only after reload":builder?.ParkStatus);
    if(builder!=null&&builder.JobSite==key&&builder.Complete&&parkErrorKey==key&&parkError!=null)job=parkError;
    if(builder!=null&&builder.JobSite==null&&lastParkSite!=null){
      SetParkSnapshot(key==lastParkSite&&CanConstructPark(site,key)?CapturePark(site,key):"");parkError=null;
    }
    lastParkSite=builder?.JobSite;
    if(parkErrorKey!=key)parkError=null;
    var ready=builder?.IsAvailable==true&&m_ParkSnapshot.Length>0&&CanConstructPark(site,key);
    if(builder!=null&&builder.RollbackSite!=null){
      if(builder.JobSite!=null)builder.RollbackSite=builder.RollbackNotice=null;
    }
    var note=parkError??(builder!=null&&key==builder.RollbackSite?builder.RollbackNotice:null);
    m_ParkFeedback.Update(note??"");
    m_ParkConstruction.Update(job??(ready?"Ready "+key:note??""));
  }
  string CapturePark(Entity site,string key){
    var active=ParkBuilder;
    active?.Identify(site,key);
    if(active!=null&&active.JobSite==key&&active.OriginalSurvey!=null)return active.OriginalSurvey;
    var raw=m_Surface.ReadMeadowPreviewGeometry(site,key);
    if(string.IsNullOrEmpty(raw))return "";
    try{
      var scene=JArray.Parse(raw);
      if(scene.Count<3)return raw;
      var area=EntityManager.GetComponentData<LandfillPreparationProject>(site).Area;
      var panels=ParkPanels(area);
      var rows=(JArray)scene[2][2];
      scene[2][2]=new JArray(rows.Where(r=>(int)r[0]!=5&&(int)r[0]!=6&&(int)r[0]!=11&&(int)r[0]!=12).Concat(panels));
      return scene.ToString(Newtonsoft.Json.Formatting.None);
    }catch(Exception ex){Mod.log.Warn("Fence survey unavailable. "+ex.Message);return raw;}
  }
  JArray ParkPanels(Entity area){
    var ids=m_Surface.LateRailIds(area);
    var guards=new HashSet<Entity>();
    if(EntityManager.HasBuffer<ParkGuardPanel>(area))
      foreach(var g in EntityManager.GetBuffer<ParkGuardPanel>(area,true))guards.Add(g.Lane);
    var selected=new HashSet<Entity>();
    using(var query=EntityManager.CreateEntityQuery(typeof(Game.Tools.Temp),typeof(Game.Net.Curve),typeof(Game.Common.Owner)))
    using(var preview=query.ToEntityArray(Allocator.Temp)){
      foreach(var e in preview){
        var t=EntityManager.GetComponentData<Game.Tools.Temp>(e);
        if(t.m_Flags!=Game.Tools.TempFlags.Select||!ids.Contains(t.m_Original)||EntityManager.HasComponent<Game.Common.Deleted>(e))continue;
        var owner=EntityManager.GetComponentData<Game.Common.Owner>(e).m_Owner;
        if(EntityManager.HasComponent<Game.Tools.Temp>(owner)&&EntityManager.GetComponentData<Game.Tools.Temp>(owner).m_Original==area&&
           EntityManager.HasComponent<Game.Net.Curve>(t.m_Original)&&EntityManager.GetComponentData<Game.Net.Curve>(e).m_Bezier.Equals(EntityManager.GetComponentData<Game.Net.Curve>(t.m_Original).m_Bezier))
          selected.Add(t.m_Original);
      }
    }
    var output=new JArray();
    foreach(var lane in ids.OrderBy(l=>l.Index)){
      if(!EntityManager.Exists(lane)||EntityManager.HasComponent<Game.Common.Deleted>(lane)||
         EntityManager.HasComponent<Game.Tools.Temp>(lane)||(EntityManager.HasComponent<Game.Tools.Hidden>(lane)&&!selected.Contains(lane))||
         !EntityManager.HasComponent<Game.Net.Curve>(lane)||!EntityManager.HasComponent<Game.Common.Owner>(lane)||
         EntityManager.GetComponentData<Game.Common.Owner>(lane).m_Owner!=area)continue;
      var b=EntityManager.GetComponentData<Game.Net.Curve>(lane).m_Bezier;
      foreach(var p in new[]{b.a,b.b,b.c,b.d})output.Add(new JArray(guards.Contains(lane)?12:11,lane.Index,p.x,p.z,lane.Version));
    }
    
    if(output.Count==0||output.Count>32000)throw new Exception("Missing live fence");
    return output;
  }
  
  void RemovePark(string key){
    try{
      var site=GetSelected();
      bool Idle()=>CanConstructPark(site,key)&&m_ConversionRequests.Count==0&&World.GetExistingSystemManaged<SimulationSystem>().selectedSpeed==0;
      if(!Idle())throw new Exception("Pause and select the completed landfill.");
      ParkBuilder.Identify(site,key);ParkBuilder.RequestChange(key,-1,Idle);parkError=null;
    }catch(Exception ex){Mod.log.Warn("PARK_REMOVE_REFUSED "+ex.Message);parkErrorKey=key;parkError=ex.Message;}
  }
  void StartParkBuild(string json)=>ProcessPark(json,false);
  void ProcessPark(string json,bool inspect){
    string token="";
    bool geometry=false;
    void Reply(string result,string message)=>m_ParkInspection.Update(new JArray(token,result,message).ToString(Newtonsoft.Json.Formatting.None));
    string key="";
    try{
      if(json==null||json.Length>3000000)throw new Exception("Invalid plan size.");
      var plan=JObject.Parse(json);
      token=(string)plan["request"]??"";
      var site=GetSelected();
      if(site==Entity.Null)throw new Exception("Select a landfill.");
      key=LandfillKey(site);
      if(!CanConstructPark(site,key)||m_ConversionRequests.Count!=0)throw new Exception("Select an idle closed landfill.");

      var d=plan["draft"];
      int k=(int)plan["kind"], count=plan["gates"].Count(), light=(int)d["lighting"];
      var lamps=plan["items"].Where(i=>(string)i[1]=="light").ToArray();
      if((string)plan["site"]!=key||k<0||k>1||k!=(int)d["kind"]||(int)plan["mode"]!=0||
         (int)d["mode"]!=0||!(bool)plan["ready"]||(float)plan["width"]!=2||count<1||count>2||count!=(int)d["count"]||
         light<0||light>3||light==0&&lamps.Length>0||light==1&&lamps.Length>count||
         lamps.Length!=plan["lights"].Count()||plan["items"].Count()>4096||
         plan["items"].Select(i=>(string)i[0]).Distinct().Count()!=plan["items"].Count())
        throw new Exception("Review the saved plan and its lighting.");
      var snapshot=CapturePark(site,key);
      if(snapshot.Length==0||snapshot!=m_ParkSnapshot){
        Mod.log.Info($"PARK_REFRESH site={key} old={m_ParkSnapshot.Length} new={snapshot.Length}");
        SetParkSnapshot(snapshot);
        throw new Exception(snapshot.Length==0?"Site survey unavailable. Reselect the landfill.":"Site survey refreshed. Select the default again or review the updated plan.");
      }
      var scene=JArray.Parse(snapshot);
      if(!scene[2][2].Any(row=>(int)row[0]==11))throw new Exception("No live outer fence.");
      var levels=(JArray)scene[2][3];
      var grid=scene[2][1];
      var terrain=World.GetExistingSystemManaged<TerrainSystem>().GetHeightData(true);
      var live=new JArray();
      int drift=0;
      foreach(var c in levels){
        float x=(float)c[0]/(float)grid[0]-(float)grid[3],z=(float)c[1]/(float)grid[2]-(float)grid[4];
        float y=TerrainUtils.SampleHeight(ref terrain,new float3(x,0,z));
        int h=(int)math.round((y+(float)grid[5])*(float)grid[1]);
        if(math.abs(h-(int)c[2])>2)drift++;
        live.Add(h);
      }
      
      scene.Add(live);
      var builder=ParkBuilder;
      bool replace=(bool?)plan["replace"]==true;
      builder.EnsureNewSite(site,replace,k);
      if(replace?(!builder.Complete||key!=builder.JobSite||k!=builder.JobKind):builder.JobSite!=null)
        throw new Exception("Park selection changed.");
      bool Allowed()=>CanConstructPark(site,key)&&m_ConversionRequests.Count==0;
      geometry=true;
      builder.CheckDesign(plan,scene,replace);
      if(!replace)builder.InspectCandidate(k);
      if(inspect){parkError=null;builder.RollbackNotice=null;m_ParkFeedback.Update("");Reply("ok","Verified");return;}
      var simulation=World.GetExistingSystemManaged<SimulationSystem>();
      var priorSpeed=simulation.selectedSpeed;if(priorSpeed!=0)simulation.selectedSpeed=0f;
      LANDFILLLIFECYCLE.Mod.log.Info($"PARK_BUILD_PAUSE site={key} before={priorSpeed} after={simulation.selectedSpeed}");
      if(simulation.selectedSpeed!=0)throw new Exception("The simulation could not pause. No work started.");
      Network.ResetOverride();controlNote.Update("");
      if(replace){builder.RequestChange(key,k,Allowed);builder.StartSpeed=priorSpeed;}
      else{
        builder.QueueSaved(k,Allowed);
        builder.StartSpeed=priorSpeed;builder.JobSite=key;builder.JobKind=k;builder.JobDraft=d;builder.OriginalSurvey=snapshot;
      }
      parkError=null;
      builder.RollbackSite=builder.RollbackNotice=null;
      m_ParkFeedback.Update("");
      m_ParkConstruction.Update("City paused for setup. Keep this landfill selected.");
    }catch(Exception ex){
      if(inspect){
        bool retry=geometry&&!ex.Message.StartsWith("Close the active")&&!ex.Message.StartsWith("Path unavailable")&&!ex.Message.StartsWith("No requested tree");
        Reply(retry?"retry":"stop",ex.Message);
        Mod.log.Info("PARK_INSPECTION_REFUSED "+token+" "+ex.Message);return;
      }
      Mod.log.Warn("PARK_PLAN_REFUSED "+ex.Message);parkErrorKey=key;parkError="Build did not start. "+ex.Message;
      m_ParkFeedback.Update(parkError);
      m_ParkConstruction.Update(parkError);
    }
  }
 }
}
