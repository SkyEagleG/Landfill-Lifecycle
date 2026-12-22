// Landfill Lifecycle park adaptation. See NOTICE.md and LICENSE.
using System;
using System.Collections.Generic;
using System.Linq;

using Game.Common;
using Game.Buildings;
using Game.Creatures;
using Game.Net;
using Game.Prefabs;
using Game.Simulation;
using Unity.Entities;
using Unity.Collections;
using Unity.Mathematics;
using Newtonsoft.Json.Linq;
using Hold=LANDFILLLIFECYCLE.LandfillCornerFenceHold;
using T=Game.Objects.Transform;
using UtilityLane=Game.Net.UtilityLane;
using SubLane=Game.Net.SubLane;
using Lane=Game.Net.Lane;
namespace LandfillParks514 {
 public partial class Probe {
   internal string JobSite, OriginalSurvey;
   internal int JobKind;
   internal JToken JobDraft;
   internal bool Complete=>RestoredPark||(!ReadOnlyPark&&trial!=null&&trial.Verified&&!clearing&&!removing);
   bool clearing,removing,rebuilding;
   int nextKind=-1,wait;
   string blocked;
   
   internal void ForgetJob(){held=abort=undo=false;StartSpeed=0;
     priorPlan=null;replaying=false;rollbackWait=0;JobSite=OriginalSurvey=blocked=null;JobDraft=null;nextKind=-1;rebuilding=clearing=removing=false;wait=0;
   }
   internal string Display(string key){
     if(JobSite==null||key!=JobSite)return "";
     var phase=Complete?"Complete":clearing||removing?"Demolition":trial?.PhaseName??"Preparing";
     return new JObject{{"site",key},{"kind",JobKind},{"complete",Complete},{"readOnly",ReadOnlyPark},{"rebuilding",rebuilding&&!Complete},{"phase",phase},
       {"elapsed",clearing||removing?0:trial?.Seconds??0},{"left",clearing||removing?-1:trial?.Remaining??-1},{"error",blocked??""},
       {"draft",Complete?JobDraft:null}}.ToString(Newtonsoft.Json.Formatting.None);
   }
   internal void RequestChange(string key,int kind,Func<bool> allowed){
     if(ReadOnlyPark||kind!=-1&&(kind!=JobKind||validated[kind]==null))throw new Exception("Select a validated plan of the current template.");
     if(!Complete||key!=JobSite)
        throw new Exception("Select the completed park and keep its template.");
     trial.CheckRemoval(kind>=0);
     priorPlan=kind>=0?(JObject)trial.FrozenPlan.DeepClone():null;replaying=false;
     blocked=null;permission=allowed;nextKind=kind;rebuilding=kind>=0;clearing=true;
   }
   void ChangeStep(){
     try{
       if(clearing&&(!permission()||World.GetExistingSystemManaged<SimulationSystem>().selectedSpeed!=0))
         throw new Exception("Keep the same closed landfill selected and stay paused.");
       if(clearing){
         trial.CheckRemoval(nextKind>=0);CheckOwnership(true);clearing=false;removing=true;SetPhase(ParkSafety.Removing);wait=0;
         trial.ClearOwned(nextKind<0?JArray.Parse(OriginalSurvey):snapshots[nextKind]);return;
       }
       if(++wait<30)return;
       if(!trial.Cleared()){
         if(wait<150)return;
         throw new Exception("Cleanup could not be verified.");
       }
       if(trial.FromArchive&&nextKind>=0){
         try{trial.VerifyRestoredCap();}
         catch(Exception){if(wait<150)return;throw;}
       }
       if(nextKind>=0){
         var updated=snapshots[nextKind];
         if(trial.FromArchive){
           CheckDesign(validated[nextKind].plan,updated);
           if(validated[nextKind]==null)throw new Exception("Restored terrain failed layout validation.");
         }
         if(trial.MissingRails(updated[2][2])!=0)throw new Exception("Restored fence verification failed.");
         OriginalSurvey=new JArray(updated.Take(3)).ToString(Newtonsoft.Json.Formatting.None);
       }
       LANDFILLLIFECYCLE.Mod.log.Info($"PARK_CLEARED site={JobSite} prior={JobKind} next={nextKind} restoredFence=true");
       FinishRemoval();trial=null;removing=false;
       if(nextKind<0){permission=null;ForgetJob();return;}
       queued=nextKind;nextKind=-1;JobDraft=validated[queued].plan["draft"];
     }catch(Exception ex){
       LANDFILLLIFECYCLE.Mod.log.Warn("PARK_CLEAR_FAILED "+ex.Message);blocked=ex.Message;clearing=false;permission=null;
       if(removing)LockInterrupted(ex);else{rebuilding=false;priorPlan=null;nextKind=-1;}
     }
   }
 }
 internal sealed partial class Site {
   internal bool Verified=>resumed&&!dead&&passedChecks;
   bool passedChecks;
   readonly System.Diagnostics.Stopwatch phaseClock=new System.Diagnostics.Stopwatch();
   internal string PhaseName="Preparing";
   internal int Seconds=0,Remaining=-1;
   int counted;
   internal void Measure(){
     if(dead||resumed)return;
     string phase=stage==1?"Paths":stage==6||stage==7?(lighting?"Lighting":"Planting and props"):
       stage==2?"Park facilities":stage==8?(cutCursor<cut.Count?"Fence openings":"Benches"):stage==3&&frames>80?"Verifying objects":stage==3?"Final checks":"Preparing";
     if(phase!=PhaseName){
       LANDFILLLIFECYCLE.Mod.log.Info($"PARK_PHASE {phase} previous={PhaseName} durationMs={phaseClock.ElapsedMilliseconds}");
       PhaseName=phase;phaseClock.Restart();counted=0;
     }
     counted++;double t=phaseClock.Elapsed.TotalSeconds;Seconds=(int)t;
     int left=stage==1?50-frames:stage==2?17-frames:stage==3?80-frames:
       stage==7?10-frames:stage==8?(cutCursor<cut.Count?15:15*(construction.plan["seats"].Count()-seatCursor+1))-frames%15:-1;
     if(stage==6){
       int size=lighting?4:24,end=lighting?order.Length:lightingStart;
       left=10+24*((end-cursor+size-1)/size)+(frames>=4?24-frames: -frames);
     }
     Remaining=left<0||counted<3?-1:Math.Max(1,(int)Math.Ceiling(left*t/counted));
   }
   uint buildFrame;
   readonly Dictionary<Entity,(Edge ends,Curve shape)> builtPaths=new Dictionary<Entity,(Edge,Curve)>();
   readonly HashSet<Entity> priorNodes=new HashSet<Entity>();
   readonly HashSet<Entity> retiring=new HashSet<Entity>();
   readonly Dictionary<Entity,(Curve curve,Lane lane)> changedRails=new Dictionary<Entity,(Curve,Lane)>();
   readonly Dictionary<Entity,(PrefabRef asset,Curve curve,Lane lane,AreaLane area,UtilityLane utility)> openings
     =new Dictionary<Entity,(PrefabRef,Curve,Lane,AreaLane,UtilityLane)>();
   Hold[] beforeRails,afterRails;
   void RememberRails(Entity area,Entity[] edits){
     beforeRails=M.GetBuffer<Hold>(area,true).ToNativeArray(Unity.Collections.Allocator.Temp).ToArray();
     foreach(var e in edits)changedRails[e]=(Get<Curve>(e),Get<Lane>(e));
     foreach(var e in cut)openings[e]=(Get<PrefabRef>(e),Get<Curve>(e),Get<Lane>(e),Get<AreaLane>(e),Get<UtilityLane>(e));
   }
   // Reload can reapply native path grading. Never write terrain to compensate.
   internal JToken CheckParkOverlay(){
     Ground();var grid=survey[2][1];int i=0,changed=0;
     foreach(var c in survey[2][3]){
       var pos=Snap(new float3((float)c[0]/(float)grid[0]-(float)grid[3],0,(float)c[1]/(float)grid[2]-(float)grid[4]));
       float scale=(float)grid[1];
       int delta=(int)math.round((pos.y+(float)grid[5])*scale)-(int)survey[3][i++];
       if(delta==0)continue;
       if(!math.isfinite(pos.y)||!(scale>0)||math.abs((float)delta)>.6f*scale||
          !builtPaths.Values.Any(q=>Colossal.Mathematics.MathUtils.Distance(q.shape.m_Bezier.xz,pos.xz,out float _)<=10f))
         throw new Exception("Terrain changed beyond the saved path footprint.");
       changed++;
     }
     Log($"PARK_OVERLAY samples={i} changed={changed}");
     return survey[3];
   }
   internal void CheckRemoval(bool replacement){
     if(!Verified||!Live(park)||!Has<PrefabRef>(park)||Get<PrefabRef>(park).m_Prefab!=prefab||math.distance(Get<T>(park).m_Position.xz,pad.xz)>.1f||!Live(cutOwner)||!Allowed()||tools.activeTool!=old||
        World.GetExistingSystemManaged<SimulationSystem>().selectedSpeed!=0||!(tools.activeTool is Game.Tools.DefaultToolSystem))
       throw new Exception("Pause and return to the default tool before editing.");
     // Standalone removal only retires proven members and restores the saved fence.
     // Native terrain can settle during load. Never reuse those heights to authorize a rebuild.
     if(replacement){if(FromArchive)CheckParkOverlay();else CheckCap();}
     else if(FromArchive)AuditRemovalSurface();
     if(SyncMasks(true)!=made.Count+seats.Count||ownedPaths.Count!=sections.Count||
        !M.HasBuffer<Hold>(cutOwner)||!M.HasBuffer<SubLane>(cutOwner)||openings.Count!=cut.Count)
       throw new Exception("Park inventory changed. Clear the selection highlight and retry.");
     ValidateRails();
     retiring.Clear();
     CollectPaths();
     CollectObjects();
     if(HasParkUsers())throw new Exception("Park is occupied or a visitor is approaching.");
   }
   void ValidateRails(){
     var current=M.GetBuffer<Hold>(cutOwner,true);
     if(current.Length!=afterRails.Length)throw new Exception("Fence layout changed.");
     for(int i=0;i<current.Length;i++){
       var a=current[i];var b=afterRails[i];
       if(!a.Incoming.Equals(b.Incoming)||!a.Outgoing.Equals(b.Outgoing)||a.Replacements.Length!=b.Replacements.Length)
         throw new Exception("Fence shape changed.");
       for(int j=0;j<a.Replacements.Length;j++)if(a.Replacements[j]!=b.Replacements[j])
         throw new Exception("Fence inventory changed.");
     }
     foreach(var r in originalFence)if(!openings.ContainsKey(r.Key)&&
       (!Live(r.Key)||!Has<Owner>(r.Key)||Get<Owner>(r.Key).m_Owner!=cutOwner||!Get<Curve>(r.Key).m_Bezier.Equals(r.Value)))
        throw new Exception("Fence was edited.");
     foreach(var r in openings.Values)if(!Has<NetLaneArchetypeData>(r.asset.m_Prefab))throw new Exception("Fence asset unavailable.");
     }
   void CollectPaths(){
     foreach(var e in ownedPaths){
       if(!Live(e)||existing.Contains(e)||Get<PrefabRef>(e).m_Prefab!=pathPrefab||!Has<Edge>(e))
         throw new Exception("A park path changed.");
       var pair=Get<Edge>(e);
       if(!builtPaths.TryGetValue(e,out var path)||path.ends.m_Start!=pair.m_Start||path.ends.m_End!=pair.m_End||
          !Has<Curve>(e)||!path.shape.m_Bezier.Equals(Get<Curve>(e).m_Bezier))
         throw new Exception("A park path was moved.");
       foreach(var n in new[]{pair.m_Start,pair.m_End}){
         if(priorNodes.Contains(n)||!Live(n)||!M.HasBuffer<ConnectedEdge>(n))throw new Exception("Shared park junction.");
         foreach(var c in M.GetBuffer<ConnectedEdge>(n,true))if(Live(c.m_Edge)&&!ownedPaths.Contains(c.m_Edge))
           throw new Exception("Disconnect external paths before redesign.");
         retiring.Add(n);
       }
       retiring.Add(e);
     }
     }
   void CollectObjects(){
     foreach(var e in made.Concat(seats))if(e!=Entity.Null)retiring.Add(e);
     if(park==Entity.Null)return;
     foreach(var o in M.GetBuffer<Game.Objects.SubObject>(park,true)){
       var e=o.m_SubObject;
       if(!Live(e)||!Has<Owner>(e)||Get<Owner>(e).m_Owner!=park||Get<PrefabRef>(e).m_Prefab!=spawnPrefab)
         throw new Exception("Park destination ownership changed.");
       retiring.Add(e);
     }
     retiring.Add(park);

   }
   bool HasParkUsers(){
     if(park!=Entity.Null&&M.HasBuffer<LocationVisitor>(park)&&M.GetBuffer<LocationVisitor>(park,true).Length>0)return true;
     using var targets=ListOf(typeof(Game.Common.Target));
     foreach(var target in targets)if(retiring.Contains(Get<Game.Common.Target>(target).m_Target))return true;
     using var walkers=ListOf(typeof(HumanCurrentLane));
     foreach(var h in walkers){
       if(Has<Game.Common.Target>(h)&&retiring.Contains(Get<Game.Common.Target>(h).m_Target))return true;
       if(Has<Divert>(h)&&retiring.Contains(Get<Divert>(h).m_Target))return true;
       var current=Get<HumanCurrentLane>(h).m_Lane;
       if(Has<Owner>(current)&&retiring.Contains(Get<Owner>(current).m_Owner))return true;
     }
     return false;
   }
   readonly Dictionary<Entity,Entity> repaired=new Dictionary<Entity,Entity>();
   JArray restoredSurvey;
   internal void ClearOwned(JArray next){
     restoredSurvey=next;
     foreach(var pair in openings){
       var r=pair.Value;
       var e=M.CreateEntity(Get<NetLaneArchetypeData>(r.asset.m_Prefab).m_AreaLaneArchetype);
       Put(e,r.asset);Put(e,new Owner(cutOwner));Put(e,r.area);Put(e,r.utility);Put(e,r.lane);Put(e,r.curve);
       Put(e,new Created());Put(e,new Updated());repaired.Add(pair.Key,e);
     }
     foreach(var r in changedRails){
       Put(r.Key,r.Value.curve);Put(r.Key,r.Value.lane);Put(r.Key,new BatchesUpdated());Put(r.Key,new Updated());
     }
     var holds=M.GetBuffer<Hold>(cutOwner);
     for(int i=0;i<beforeRails.Length;i++){
       var h=beforeRails[i];
       for(int j=0;j<h.Replacements.Length;j++)if(repaired.TryGetValue(h.Replacements[j],out var e))h.Replacements[j]=e;
       foreach(var panel in h.Replacements)if(panel.Index<0||!Live(panel))throw new Exception("Unresolved fence replacement");
        holds[i]=h;
     }
     var lanes=M.GetBuffer<SubLane>(cutOwner);
     for(int i=lanes.Length-1;i>=0;i--)if(openings.ContainsKey(lanes[i].m_SubLane))lanes.RemoveAt(i);
     foreach(var e in repaired.Values)lanes.Add(new SubLane{m_SubLane=e});
     if(next!=null)foreach(var row in next[2][2]){
       if((int)row[0]!=11)continue;
       if(repaired.TryGetValue(new Entity{Index=(int)row[1],Version=(int)row[4]},out var e)){row[1]=e.Index;row[4]=e.Version;}
     }
     foreach(var e in retiring)Put(e,new Deleted());
   }
   void AuditRemovalSurface(){
     Ground();var grid=survey[2][1];float scale=(float)grid[1];
     if(!(scale>0)||!math.isfinite(scale))throw new Exception("Invalid saved survey scale.");
     int i=0,changed=0;float min=0,max=0;
     foreach(var c in survey[2][3]){
       var p=Snap(new float3((float)c[0]/(float)grid[0]-(float)grid[3],0,(float)c[1]/(float)grid[2]-(float)grid[4]));
       float delta=(math.round((p.y+(float)grid[5])*scale)-(int)survey[3][i++])/scale;
       if(!math.isfinite(delta))throw new Exception("Invalid terrain sample.");
       if(delta!=0)changed++;
       min=math.min(min,delta);max=math.max(max,delta);
     }
     LANDFILLLIFECYCLE.Mod.log.Info($"PARK_REMOVE_SURFACE samples={i} changed={changed} min={min} max={max}");
   }
   internal void VerifyRestoredCap()=>CheckCap(false);
   internal bool Cleared()=>restoredSurvey!=null&&MissingRails(restoredSurvey[2][2])==0&&retiring.All(e=>!Live(e))&&repaired.Values.All(e=>Live(e)&&Has<Owner>(e)&&Get<Owner>(e).m_Owner==cutOwner);
 }
}
