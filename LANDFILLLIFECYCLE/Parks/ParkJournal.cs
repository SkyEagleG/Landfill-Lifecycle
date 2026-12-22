// Private integration candidate. Only a verified live session may edit a park.
// Loaded records support inspection. Never reconstruct deletion rights from geometry.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Colossal.Serialization.Entities;
using Game;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Newtonsoft.Json.Linq;
using Unity.Collections;
using Unity.Entities;

namespace LandfillParks514 {
    public struct ParkLedger : IComponentData, ISerializable {
        public int Version, Kind, Phase, Bytes, Members;
        public void Serialize<W>(W w) where W:IWriter {
            w.Write(Version); w.Write(Kind); w.Write(Phase); w.Write(Bytes); w.Write(Members);
        }
        public void Deserialize<R>(R r) where R:IReader {
            r.Read(out Version); r.Read(out Kind); r.Read(out Phase); r.Read(out Bytes); r.Read(out Members);
        }
    }
    [InternalBufferCapacity(0)]
    public struct ParkDraftByte : IBufferElementData, ISerializable {
        public byte Value;
        public void Serialize<W>(W w) where W:IWriter => w.Write(Value);
        public void Deserialize<R>(R r) where R:IReader => r.Read(out Value);
    }
    [InternalBufferCapacity(0)]
    public struct ParkMember : IBufferElementData, ISerializable {
        public const int Provider=1, Path=2, Seat=3, PlantOrLamp=4, Destination=5, FenceOwner=6;
        public Entity Item;
        public int Role;
        public void Serialize<W>(W w) where W:IWriter { w.Write(Item); w.Write(Role); }
        public void Deserialize<R>(R r) where R:IReader { r.Read(out Item); r.Read(out Role); }
    }

    public partial class Probe {
        EntityQuery records, buildings;
        Entity ownerSite;
        bool restored, checkedLoad, legacyLock;
        string recovery;
        const string Unsafe = "Park work is incomplete or ownership could not be verified. Do not overwrite the original city. Restore the pre-construction save.";
        internal string SafetyMessage => recovery;
        internal bool ReadOnlyPark => restored || recovery!=null;
        internal bool RestoredPark => restored && recovery==null;
        internal bool IsAvailable => started && checkedLoad && !ReadOnlyPark && !legacyLock;
        readonly Dictionary<Entity,Site> parks=new Dictionary<Entity,Site>();
        readonly HashSet<Entity> invalid=new HashSet<Entity>();
        int slot;
        bool Changing=>rollbackWait>0||clearing||removing||queued>=0||trial!=null&&!trial.Verified&&!ReadOnlyPark;
        internal void Identify(Entity site,string key) {
            if(!started||!checkedLoad||Changing||site==Entity.Null)return;
            if(ownerSite==site && (JobSite==key || JobSite==null&&!parks.ContainsKey(site)&&!invalid.Contains(site)))return;
            ForgetJob();trial=null;ownerSite=site;restored=false;recovery=null;
            if(invalid.Contains(site)){restored=true;recovery=Unsafe;JobSite=key;return;}
            if(!parks.TryGetValue(site,out var current))return;
            trial=current;slot=current.layout.Key;JobSite=key;
            JobKind=(int)current.FrozenPlan["kind"]; JobDraft=current.FrozenPlan["draft"];
            OriginalSurvey=current.SurveyCopy(key).ToString(Newtonsoft.Json.Formatting.None);
        }
        void ReadCity(){
            using var saved=records.ToEntityArray(Allocator.Temp);
            foreach(var site in saved){
                ownerSite=site;
                ReadOne();
                if(!parks.ContainsKey(site))invalid.Add(site);
            }
            ownerSite=Entity.Null;restored=false;recovery=null;ForgetJob();checkedLoad=true;
        }
        internal void EnsureNewSite(Entity site,bool replace,int kind) {
            if(!IsAvailable||Changing||ownerSite!=site||invalid.Count!=0)
                throw new InvalidOperationException("Another job is active or a park needs recovery.");
            if(replace){
                if(!Complete||trial==null||!parks.ContainsKey(site)||JobKind!=kind)
                    throw new InvalidOperationException("Choose the existing park template.");
                slot=trial.layout.Key;return;
            }
            if(JobSite!=null||trial!=null||EntityManager.HasComponent<ParkLedger>(site)||
               EntityManager.HasBuffer<ParkMember>(site)||EntityManager.HasBuffer<ParkDraftByte>(site)||
               EntityManager.HasBuffer<ParkProof>(site))
                throw new InvalidOperationException("This site already has a park record.");
            if(HasUntrackedProvider())throw new InvalidOperationException("An untracked legacy park prevents safe construction.");
            slot=ParkSafety.FreeSlot(kind,parks.Values.Select(v=>v.layout.Key));
            if(slot==0)throw new InvalidOperationException("Both park slots for this template are in use.");
        }
        protected override void OnGamePreload(Purpose purpose,GameMode mode) {
            EndSession();
            base.OnGamePreload(purpose,mode);
        }
        protected override void OnGameLoadingComplete(Purpose purpose,GameMode mode) {
            base.OnGameLoadingComplete(purpose,mode);
            // Defer inspection until the first active gameplay update.
            started=false;
        }
        protected override void OnDestroy() {
            EndSession();
            base.OnDestroy();
        }
        void EndSession() {
            try { trial?.EndTransient(); }
            catch(Exception ex) { LANDFILLLIFECYCLE.Mod.log.Warn("Park tool reset: "+ex.Message); }
            parks.Clear();invalid.Clear();sites.Clear(); ForgetJob(); queued=-1; trial=null; permission=null;
            failed=started=checkedLoad=restored=legacyLock=false;
            drafts.Clear(); Array.Clear(validated,0,2); Array.Clear(snapshots,0,2);
            ownerSite=Entity.Null; recovery=null;
        }
        bool LiveMember(Entity e) => e!=Entity.Null && EntityManager.Exists(e) &&
            !EntityManager.HasComponent<Deleted>(e) && !EntityManager.HasComponent<Game.Tools.Temp>(e);
        bool HasUntrackedProvider() {
            using var entries=buildings.ToEntityArray(Allocator.Temp);
            var system=World.GetExistingSystemManaged<PrefabSystem>();
            foreach(var entity in entries){
                if(parks.Values.Any(v=>v.Provider==entity))continue;
                var r=EntityManager.GetComponentData<PrefabRef>(entity);
                if(system.TryGetPrefab<BuildingPrefab>(r.m_Prefab,out var def) && def!=null &&
                    def.name.StartsWith("LandfillParks514_",StringComparison.Ordinal)) return true;
            }
            return false;
        }
        void CheckOwnership(bool complete){
            if(invalid.Count!=0||!LiveMember(ownerSite)||trial==null)
                throw new InvalidOperationException("Park ownership unavailable");
            var other=new List<Entity>();
            using var saved=records.ToEntityArray(Allocator.Temp);
            foreach(var site in saved){
                if(site==ownerSite)continue;
                if(!parks.ContainsKey(site)||!EntityManager.HasBuffer<ParkMember>(site))
                    throw new InvalidOperationException("Another park is unverified");
                foreach(var member in EntityManager.GetBuffer<ParkMember>(site,true))other.Add(member.Item);
            }
            if(!ParkSafety.Exclusive(trial.Retiring,other))
                throw new InvalidOperationException("Another park shares these objects");
            if(!complete)return;
            var current=trial.InventoryForSave().ToDictionary(x=>x.Item,x=>x.Role);
            var stored=EntityManager.GetBuffer<ParkMember>(ownerSite,true);
            if(stored.Length!=current.Count)throw new InvalidOperationException("Park inventory changed");
            foreach(var x in stored){
                if(!current.TryGetValue(x.Item,out var role)||role!=x.Role)
                    throw new InvalidOperationException("Park ownership changed");
                current.Remove(x.Item);
            }
        }
        void ReadOne() {
            try {
                var em=EntityManager;
                var h=em.GetComponentData<ParkLedger>(ownerSite);
                JobKind=h.Kind==1?1:0;
                if(!LiveMember(ownerSite) || !em.HasBuffer<ParkMember>(ownerSite) ||
                   !em.HasBuffer<ParkDraftByte>(ownerSite)) return;
                var data=em.GetBuffer<ParkDraftByte>(ownerSite,true);
                var members=em.GetBuffer<ParkMember>(ownerSite,true);
                if(!ParkSafety.CanRead(h.Version,h.Kind,h.Phase,data.Length,h.Bytes,members.Length,h.Members)) return;
                byte[] raw=new byte[data.Length];
                for(int i=0;i<raw.Length;i++) raw[i]=data[i].Value;
                var archive=JObject.Parse(ParkCodec.Unpack(raw));
                int id=(int)archive["slot"];
                if((id!=JobKind+1&&id!=JobKind+4)||parks.Values.Any(v=>v.layout.Key==id))return;
                var seen=new HashSet<Entity>();
                Entity provider=Entity.Null;
                int paths=0, areas=0, destinations=0;
                foreach(var member in members) {
                    var e=member.Item;
                    if(!LiveMember(e)||!seen.Add(e)) return;
                    switch(member.Role) {
                        case ParkMember.Provider:
                            if(provider!=Entity.Null||!em.HasComponent<Game.Buildings.LeisureProvider>(e)||
                               !em.HasComponent<PrefabRef>(e)||!World.GetExistingSystemManaged<PrefabSystem>()
                               .TryGetPrefab<BuildingPrefab>(em.GetComponentData<PrefabRef>(e).m_Prefab,out var asset)||
                               asset==null||asset.name!="LandfillParks514_v18_"+id) return;
                            provider=e; break;
                        case ParkMember.Path:
                            if(!em.HasComponent<Edge>(e)) return;
                            paths++; break;
                        case ParkMember.FenceOwner:
                            if(!em.HasComponent<LANDFILLLIFECYCLE.LandfillPreparationProject>(ownerSite)||
                               em.GetComponentData<LANDFILLLIFECYCLE.LandfillPreparationProject>(ownerSite).Area!=e) return;
                            areas++; break;
                        case ParkMember.Destination:
                            if(provider==Entity.Null||!em.HasComponent<Owner>(e)||em.GetComponentData<Owner>(e).m_Owner!=provider) return;
                            destinations++; break;
                        case ParkMember.Seat:
                        case ParkMember.PlantOrLamp:
                            if(!em.HasComponent<Game.Objects.Transform>(e)) return;
                            break;
                        default: return;
                    }
                }
                if(provider==Entity.Null||areas!=1||paths==0||destinations==0) return;
                var draft=archive["plan"]["draft"];
                if((int?)draft["kind"]!=JobKind || !(draft["gates"] is JArray)) return;
                var def=definitions[id];
                var site=new Site(World,humans,201+id,def.layout,def);
                site.ImportArchive(ownerSite,archive,members.ToNativeArray(Allocator.Temp).ToArray());
                parks.Add(ownerSite,site);
            } catch(Exception ex) {
                restored=true; recovery=Unsafe;
                LANDFILLLIFECYCLE.Mod.log.Warn("Park reload blocked: "+ex.Message);
            }
        }
        void StartLedger() {
            var raw=Encoding.UTF8.GetBytes(JobDraft.ToString(Newtonsoft.Json.Formatting.None));
            if(rebuilding&&LiveMember(ownerSite)&&EntityManager.HasComponent<ParkLedger>(ownerSite)){
                if(EntityManager.GetComponentData<ParkLedger>(ownerSite).Phase!=ParkSafety.Removing)throw new InvalidOperationException("Replacement state changed");
                SetPhase(ParkSafety.Placing);return;
            }
            if(raw.Length>ParkSafety.MaxDraft || !LiveMember(ownerSite) || EntityManager.HasComponent<ParkLedger>(ownerSite))
                throw new InvalidOperationException("Changed park site or excessive draft size");
            var em=EntityManager;
            em.AddComponentData(ownerSite,new ParkLedger{Version=ParkSafety.Schema,Kind=JobKind,Phase=ParkSafety.Placing,Bytes=raw.Length});
            em.AddBuffer<ParkMember>(ownerSite);
            var bytes=em.AddBuffer<ParkDraftByte>(ownerSite);
            bytes.ResizeUninitialized(raw.Length);
            for(int i=0;i<raw.Length;i++) bytes[i]=new ParkDraftByte{Value=raw[i]};
        }
        void TemplateStyle(bool restore){
            try{World.GetExistingSystemManaged<LANDFILLLIFECYCLE.LandfillSurfacePrototype>()?.ApplyParkStyle(ownerSite,JobKind,restore);}
            catch(Exception ex){LANDFILLLIFECYCLE.Mod.log.Warn("PARK_FENCE_STYLE_FAILED "+ex);}
        }
        void SetPhase(int phase) {
            var em=EntityManager;
            var h=em.GetComponentData<ParkLedger>(ownerSite);
            if(h.Version!=ParkSafety.Schema||h.Kind!=JobKind) throw new InvalidOperationException("Park record changed");
            if(phase==ParkSafety.Built){
                var entries=trial.InventoryForSave();
                var archive=trial.ExportArchive(ownerSite);
                var bytes=em.GetBuffer<ParkDraftByte>(ownerSite);
                bytes.ResizeUninitialized(archive.Length);
                for(int i=0;i<archive.Length;i++)bytes[i]=new ParkDraftByte{Value=archive[i]};
                h.Bytes=archive.Length;
                var buffer=em.GetBuffer<ParkMember>(ownerSite);
                buffer.Clear();
                foreach(var entry in entries) buffer.Add(entry);
                h.Members=buffer.Length;
            }
            h.Phase=phase;
            em.SetComponentData(ownerSite,h);
            if(phase==ParkSafety.Built){
                parks[ownerSite]=trial;
                TemplateStyle(false);
                blocked=replaying?"Previous design reconstructed. Verify native costs before saving.":null;
                priorPlan=null;replaying=rebuilding=false;
            }
        }
        void LockCompleted() {
            // A post-build inspection fault cannot authorize demolition or invalidate a committed save.
            invalid.Add(ownerSite);
            recovery=blocked="Park inspection stopped. Reload the last verified save before editing.";
            permission=null;
            LANDFILLLIFECYCLE.Mod.log.Warn("PARK_INSPECTION_STOPPED "+trial.Progress);
        }
        void LockInterrupted(Exception reason) {
            rollbackWait=0;invalid.Add(ownerSite);parks.Remove(ownerSite);recovery=blocked=reason.Message+". Try Development > Undo park conversion. If ownership cannot be verified, reload the pre-build save without saving."; permission=null; queued=-1; clearing=removing=false;
            LANDFILLLIFECYCLE.Mod.log.Warn("Park locked: "+reason.Message);
            try { trial?.StopJob(reason); }
            catch(Exception ex) { LANDFILLLIFECYCLE.Mod.log.Warn("Park stop: "+ex.Message); }
            try { if(LiveMember(ownerSite)&&EntityManager.HasComponent<ParkLedger>(ownerSite)) SetPhase(ParkSafety.Interrupted); }
            catch(Exception ex) { LANDFILLLIFECYCLE.Mod.log.Warn("Park record: "+ex.Message); }
        }
        void FinishRemoval() {
            var em=EntityManager;
            if(!LiveMember(ownerSite)||em.GetComponentData<ParkLedger>(ownerSite).Phase!=ParkSafety.Removing)
                throw new InvalidOperationException("Missing park removal record");
            parks.Remove(ownerSite);
            if(em.HasBuffer<ParkProof>(ownerSite))em.RemoveComponent<ParkProof>(ownerSite);
            if(nextKind>=0)return;
            TemplateStyle(true);
            em.RemoveComponent<ParkMember>(ownerSite);
            em.RemoveComponent<ParkDraftByte>(ownerSite);
            em.RemoveComponent<ParkLedger>(ownerSite);
            if(nextKind<0)ownerSite=Entity.Null;
        }
    }

    internal sealed partial class Site {
        internal Entity Provider=>park;
        internal IEnumerable<Entity> Retiring=>retiring;
        internal bool FailedVerification => dead || (resumed&&!passedChecks);
        internal void EndTransient() { try { RestoreGeometry(); } finally { Release(); } }
        internal List<ParkMember> InventoryForSave() {
            var result=new List<ParkMember>();
            var seen=new HashSet<Entity>();
            void Track(Entity item,int role) {
                if(!Live(item)||!seen.Add(item)) throw new InvalidOperationException("Missing or repeated park member");
                result.Add(new ParkMember{Item=item,Role=role});
            }
            Track(park,ParkMember.Provider);
            Track(cutOwner,ParkMember.FenceOwner);
            foreach(var item in ownedPaths) Track(item,ParkMember.Path);
            foreach(var item in seats) Track(item,ParkMember.Seat);
            foreach(var item in made) Track(item,ParkMember.PlantOrLamp);
            int destinations=0;
            foreach(var sub in M.GetBuffer<Game.Objects.SubObject>(park,true)) {
                Entity item=sub.m_SubObject;
                if(!Has<Owner>(item)||Get<Owner>(item).m_Owner!=park) throw new InvalidOperationException("Unowned park destination");
                Track(item,ParkMember.Destination); destinations++;
            }
            if(destinations==0 || ownedPaths.Count==0) throw new InvalidOperationException("Missing destinations or paths");
            return result;
        }
    }
}
