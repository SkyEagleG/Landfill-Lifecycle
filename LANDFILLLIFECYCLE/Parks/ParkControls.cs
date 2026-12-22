using System;
using Game.Simulation;

namespace LandfillParks514 {
 public partial class Probe {
    bool held,abort,undo;
    internal float StartSpeed;
    internal bool Busy => Changing;
    internal string Controls(string key) {
        if(key!=JobSite||JobSite==null)return "";
        if(recovery!=null)return "recovery";
        if(rollbackWait>0)return "cleanup";
        if(removing||clearing)return nextKind>=0?"replacing":"cleanup";
        if(Complete)return "built";
        if(abort)return "aborting";
        if(held)return trial==null||trial.AtHold?"held":"holding";
        return trial?.ClockState??"working";
    }
    internal void Control(string key,string action,Func<bool> allowed){
        if(JobSite!=key||key==null)throw new Exception("Select the landfill with the active park.");
        var sim=World.GetExistingSystemManaged<SimulationSystem>();
        if(action=="undo"||action=="abort"){
            if(trial!=null)trial.CancelClockRestore();
            StartSpeed=0;
            if(rollbackWait>0){if(action=="undo")priorPlan=null;return;}
            if(recovery!=null){
                if(trial==null||trial.FromArchive||trial.Verified||!invalid.Contains(ownerSite)||!LiveMember(ownerSite)||
                   !EntityManager.HasComponent<ParkLedger>(ownerSite)||EntityManager.GetComponentData<ParkLedger>(ownerSite).Phase!=ParkSafety.Interrupted)
                   throw new Exception("No intact live construction record. Load your pre-build save without saving this city.");
                sim.selectedSpeed=0;
                trial.PreflightRollback(true);
                invalid.Remove(ownerSite);
                try{CheckOwnership(false);}catch{invalid.Add(ownerSite);throw;}
                recovery=null;restored=false;priorPlan=null;replaying=false;
                AttemptRollback(new Exception("Developer recovery requested"),true);
                return;
            }
            if(Complete){
                if(action!="undo")throw new Exception("Construction finished. Use demolition.");
                sim.selectedSpeed=0;
                RequestChange(key,-1,allowed);return;
            }
            if(removing||clearing){
                if(action=="undo"){sim.selectedSpeed=0;nextKind=-1;priorPlan=null;rebuilding=false;}
                else if(clearing){clearing=false;rebuilding=false;permission=null;nextKind=-1;priorPlan=null;}
                return;
            }
            if(trial==null&&queued>=0&&rebuilding&&action=="undo"){
                nextKind=-1;FinishRemoval();permission=null;queued=-1;ForgetJob();return;
            }
            if(trial==null&&queued>=0&&!rebuilding){
                queued=-1;permission=null;ForgetJob();RollbackSite=key;RollbackNotice="Canceled before placement.";return;
            }
            if(trial==null&&queued<0)throw new Exception("No active conversion.");
            sim.selectedSpeed=0;abort=true;held=false;undo=action=="undo";
            return;
        }
        if(!Changing||abort||removing||clearing||rollbackWait>0||ReadOnlyPark)throw new Exception("No pausable construction.");
        if(action=="sync"){
            if(trial==null)throw new Exception("Wait for construction to start.");
            held=false;trial.SyncClock();return;
        }
        if(action=="hold"){held=true;StartSpeed=0;trial?.CancelClockRestore();}
        else if(action=="continue"){held=false;trial?.ProtectedResume();}
        else throw new Exception("Unknown park action.");
    }
    bool WaitForControl(){
        if(trial==null||trial.Verified||trial.FailedVerification)return false;
        if(abort&&trial.Settled){
            if(undo){priorPlan=null;replaying=false;}
            abort=held=undo=false;
            AttemptRollback(new Exception("Construction canceled"),true);return true;
        }
        return trial.WaitAtCheckpoint(held,abort);
    }
 }
 internal sealed partial class Site {
    bool followClock,waiting;
    internal bool UsedCityClock=>followClock;
    internal string ClockState=>waiting?"clockPaused":followClock?"clock":"working";
    internal bool AtHold=>Settled&&!trialGeometry&&!phaseClock.IsRunning;
    internal bool Settled=>!pathCommitPending&&!plantCommitPending&&!gateCommitPending&&
        (stage==6&&frames<4||stage==7||stage==8||stage==3||stage==1&&frames<4||stage==2&&step==5);
    internal void Follow(float speed){
        if(speed<=0)return;
        followClock=true;
        if(trialGeometry)clockAfterPaths=speed;
        else World.GetExistingSystemManaged<SimulationSystem>().selectedSpeed=speed;
    }
    internal void SyncClock(){ followClock=true; }
    internal void CancelClockRestore(){clockAfterPaths=0;}
    internal void ProtectedResume(){
        clockAfterPaths=0;followClock=waiting=false;
        World.GetExistingSystemManaged<SimulationSystem>().selectedSpeed=0;
    }
    internal bool WaitAtCheckpoint(bool hold,bool stopping){
        var sim=World.GetExistingSystemManaged<SimulationSystem>();
        if(sim.selectedSpeed>0&&!stopping){
            followClock=true;
            if(trialGeometry&&!hold)clockAfterPaths=sim.selectedSpeed;
        }
        // Never leave a temporary path prefab override installed during a pause.
        if(trialGeometry){
            sim.selectedSpeed=0;
            if(sim.selectedSpeed!=0)throw new Exception("Path placement needs a paused city.");
            return false;
        }
        waiting=followClock&&sim.selectedSpeed==0&&!stopping;
        if((hold||waiting)&&Settled){phaseClock.Stop();return true;}
        if(!phaseClock.IsRunning)phaseClock.Start();
        return false;
    }
 }
}