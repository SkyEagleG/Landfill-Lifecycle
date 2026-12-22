// Revert only known, settled, isolated modifications. Never infer ownership by distance.
using System;
using System.Linq;
using Game.Common;
using Game.Simulation;
using Game.Prefabs;
using Unity.Entities;
using Unity.Mathematics;
using Newtonsoft.Json.Linq;
using T=Game.Objects.Transform;
namespace LandfillParks514 {
 public partial class Probe {
    JObject priorPlan;
    bool replaying;
    int rollbackWait;
    internal string RollbackSite,RollbackNotice;
    string rollbackCause;
    void AttemptRollback(Exception reason,bool userRequest=false){
        World.GetExistingSystemManaged<SimulationSystem>().selectedSpeed=0;held=abort=undo=false;
        rollbackCause=reason.Message.Replace(" / Reload without saving","");
        if(userRequest) LANDFILLLIFECYCLE.Mod.log.Info("PARK_ABORT_REQUESTED site="+JobSite+" kind="+JobKind); else LANDFILLLIFECYCLE.Mod.log.Warn("PARK_BUILD_FAILED site="+JobSite+" kind="+JobKind+" reason="+reason);
        try{
            if(trial==null||replaying||removing||clearing||!LiveMember(ownerSite))
                throw new InvalidOperationException("Cannot start another automatic recovery");
            trial.StopJob(reason);
            trial.PreflightRollback(userRequest||trial.UsedCityClock);CheckOwnership(false);
            SetPhase(ParkSafety.Removing);
            trial.Revert(snapshots[JobKind]);
            rollbackWait=1;
            blocked="Reverting incomplete construction. Remain paused and do not save.";
        }catch(Exception err){
            LockInterrupted(new Exception(reason.Message+" / rollback refused: "+err.Message));
        }
    }
    void CheckRollback(){
        if(++rollbackWait<30)return;
        if(!trial.Cleared()){
            if(rollbackWait<180)return;
            rollbackWait=0;LockInterrupted(new Exception("Incomplete rollback"));return;
        }
        rollbackWait=0;
        if(priorPlan==null){
            var failedSite=JobSite;
            nextKind=-1;FinishRemoval();trial=null;ForgetJob();
            RollbackSite=failedSite;
            RollbackNotice="Construction stopped. "+rollbackCause+" Partial work removed. Check costs, then select the default or customize a new layout.";
            LANDFILLLIFECYCLE.Mod.log.Warn("PARK_ROLLBACK incomplete placement removed. Verify costs.");
            return;
        }
        trial.VerifyRestoredCap();
        // Revalidate the prior layout against the restored rails, before one replay attempt.
        var previous=(JObject)priorPlan.DeepClone();previous["site"]=JobSite;
        var scene=snapshots[JobKind];
        CheckDesign(previous,scene);
        if(validated[JobKind]==null)throw new Exception("Previous design no longer fits");
        OriginalSurvey=new JArray(scene.Take(3)).ToString(Newtonsoft.Json.Formatting.None);
        JobDraft=previous["draft"];nextKind=JobKind;FinishRemoval();nextKind=-1;
        replaying=true;rebuilding=true;trial=null;queued=JobKind;
        blocked="Restoring the previous park. Keep paused and do not save.";
    }
 }
 internal sealed partial class Site {
    bool pathCommitPending,plantCommitPending,gateCommitPending;
    internal void PreflightRollback(bool userRequest=false){
        var sim=World.GetExistingSystemManaged<SimulationSystem>();
        if(!ParkSafety.RollbackAllowed(Allowed() && sim.selectedSpeed==0,sim.frameIndex==buildFrame||(userRequest&&Settled&&dead),
            pathCommitPending,plantCommitPending,gateCommitPending,tools==null||tools.activeTool is Game.Tools.DefaultToolSystem))
            throw new Exception("Unsettled native operation or simulation changed");
        if(survey==null)throw new Exception("No terrain baseline");
        // Removing verified members never writes the terrain. Rebuilds still validate the original cap.
        AuditRemovalSurface();
        if(openings.Count!=0){
            if(!Live(cutOwner)||beforeRails==null||afterRails==null||cutCursor!=cut.Count)
                throw new Exception("Fence work unfinished");
            ValidateRails();
        }else if(MissingRails(survey[2][2])!=0)throw new Exception("Fence changed");
        if(park!=Entity.Null&&(!Live(park)||Get<PrefabRef>(park).m_Prefab!=prefab||
            math.distance(Get<T>(park).m_Position.xz,pad.xz)>.1f))throw new Exception("Companion changed");
        if(ownedPaths.Count>0&&ownedPaths.Count!=sections.Count)throw new Exception("Partial network");
        if(ownPlants.Count!=made.Count(e=>e!=Entity.Null)||ownSeats.Count!=seats.Count||
           SyncMasks(true)!=ownPlants.Count+ownSeats.Count)throw new Exception("Unverified planting");
        retiring.Clear();CollectPaths();CollectObjects();
        if(HasParkUsers())throw new Exception("Park is in use");
    }
    internal void Revert(JArray scene){
        if(openings.Count>0){ClearOwned(scene);return;}
        restoredSurvey=scene;
        foreach(var e in retiring)Put(e,new Deleted());
    }
 }
}
