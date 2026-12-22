using System;
using Colossal.Serialization.Entities;
using Unity.Entities;

namespace LANDFILLLIFECYCLE
{
    // Separate component keeps the original work record readable on older saves.
    public struct LandfillResetApproval : IComponentData, ISerializable
    {
        internal int Stage, Scale, Planners, Engineers;
        internal uint Left;
        internal bool Capped;
        internal static readonly int[] Seconds = { 120,20,75,60,60 };
        // Zero is reserved for the two-second developer schedule.
        internal uint Duration(int stage) => (uint)(Scale == 0 ? 2 : Seconds[stage]*Scale)*CoverStageClock.TicksPerSecond;
        internal uint RestoreTicks => Duration(1);
        internal uint AbortLeft {
            get {
                if(Stage>=Seconds.Length) return 0;
                uint remaining=Left;
                for(int i=Stage+1;i<Seconds.Length;i++) remaining+=Duration(i);
                return remaining;
            }
        }
        internal void Tick(uint dt, double area)
        {
            while(dt>0 && Stage<Seconds.Length)
            {
                var delta=Math.Min(dt,Left);
                Left-=delta;
                dt-=delta;
                if(Stage==1 && Left<=Duration(1)/2 && Planners<0)
                {
                    // Narrative staff only. One team per 5 hectares, capped at six.
                    int teams=(int)Math.Ceiling(Math.Max(1,Math.Min(6,area/50000d)));
                    var random=new System.Random(Guid.NewGuid().GetHashCode());
                    Planners=random.Next(teams+1);
                    Engineers=random.Next(2*teams+1);
                }
                if(Left>0) break;
                Stage++;
                if(Stage<Seconds.Length) Left=Duration(Stage);
            }
        }
        public void Serialize<T>(T w) where T:IWriter
        { w.Write(Stage); w.Write(Scale); w.Write(Planners); w.Write(Engineers); w.Write(Left); w.Write(Capped); }
        public void Deserialize<T>(T r) where T:IReader
        { r.Read(out Stage); r.Read(out Scale); r.Read(out Planners); r.Read(out Engineers); r.Read(out Left); r.Read(out Capped); }
    }

    public sealed partial class LandfillPreparationSystem
    {
        private void BeginCouncilReset(Entity site,bool original,bool capped)
        {
            var reason=TryRead(site,out var project)
                ? CouncilBlocker(site,project,original,capped,false)
                : "The recorded project is missing.";
            if(reason.Length!=0) { ReportRegrade(site,"Review not started. "+reason); return; }
            var approval=new LandfillResetApproval { Scale=Setting.FastWork ? 0 : LandfillWorkPolicy.CurrentTimeScale, Planners=-1, Engineers=-1, Capped=capped };
            approval.Left=approval.Duration(0);
            EntityManager.AddComponentData(site,approval);
            EntityManager.AddComponentData(site,new LandfillRegradeWork{Original=original});
            ReportRegrade(site,"Council review started. You can abort until final approval.");
        }

        private void StopCouncilReset(Entity site,string reason)
        {
            EntityManager.RemoveComponent<LandfillResetApproval>(site);
            EntityManager.RemoveComponent<LandfillRegradeWork>(site);
            ReportRegrade(site,reason);
        }

        private bool AwaitCouncil(Entity site,uint elapsed,ref LandfillRegradeWork work)
        {
            var a=EntityManager.GetComponentData<LandfillResetApproval>(site);
            if(!TryRead(site,out var project))
            {
                StopCouncilReset(site,"Reset stopped. The recorded project is unavailable.");
                return true;
            }
            if(a.Stage<5)
            {
                if(elapsed==0) return true;
                a.Tick(elapsed,project.AreaM2);
                EntityManager.SetComponentData(site,a);
                if(a.Stage<5) return true;
            }
            if(a.Stage==5)
            {
                var blocker=CouncilBlocker(site,project,work.Original,a.Capped,true);
                if(blocker.Length!=0)
                {
                    StopCouncilReset(site,"Reset stopped before demolition. "+blocker);
                    return true;
                }
                if(a.Capped)
                {
                    var error=m_Surface.ResetCapping(site,forRegrade:true);
                    if(!string.IsNullOrEmpty(error)) { StopCouncilReset(site,error); return true; }
                    a.Stage=6;
                    EntityManager.SetComponentData(site,a);
                    ReportRegrade(site,"Final approval granted. Removing the verified cover.");
                    return true;
                }
            }
            if(a.Stage==6)
            {
                if(m_Surface.Busy || m_Surface.RegradeRemovalPending) return true;
                if(m_Closure.GetPhase(site)!=LandfillLifecyclePhase.Operating || m_Surface.HasCappingPlan(site))
                {
                    StopCouncilReset(site,"Cover removal could not finish. Check Capping before retrying.");
                    return true;
                }
            }
            if(a.Stage<7)
            {
                a.Stage=7;
                EntityManager.SetComponentData(site,a);
                work.Remaining=a.RestoreTicks;
                EntityManager.SetComponentData(site,work);
                ReportRegrade(site,"Final approval granted. Checking the recorded grade.");
                return true;
            }
            return false;
        }
    }

    public partial class LandfillSurfacePrototype
    {
        internal bool RegradeRemovalPending => m_CappingCancellation==CappingCancellation.Regrade;
    }
}
