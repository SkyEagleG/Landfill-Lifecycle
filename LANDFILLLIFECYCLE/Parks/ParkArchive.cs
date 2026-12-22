// Private park safety R2. Serialize game references via the city reader, never raw entity IDs.
using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Text;
using System.IO.Compression;
using Colossal.Serialization.Entities;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Unity.Entities;
using Unity.Mathematics;
using Newtonsoft.Json.Linq;
using Hold=LANDFILLLIFECYCLE.LandfillCornerFenceHold;
using Transform=Game.Objects.Transform;
using UtilityLane=Game.Net.UtilityLane;

namespace LandfillParks514 {
 [InternalBufferCapacity(0)]
 public struct ParkProof : IBufferElementData, ISerializable {
    public const int Panel=1, Gap=2, Edited=3, Row=4, Slot=5, Path=6, Object=7;
    public int Type,Index,Group;
    public Entity Item,A,B;
    public Curve Shape,Prior;
    public Lane Original;
    public AreaLane Area;
    public UtilityLane Utility;
    public float3 Position;
    public void Serialize<W>(W w) where W:IWriter {
        w.Write(Type);w.Write(Index);w.Write(Group);w.Write(Item);
        if(Type==Path){w.Write(A);w.Write(B);}
        if(Type==Object)w.Write(Position);
        if(Type==Row||Type==Path||Type==Panel||Type==Edited) Shape.Serialize(w);
        if(Type==Row||Type==Edited||Type==Gap) Prior.Serialize(w);
        if(Type==Gap||Type==Edited) Original.Serialize(w);
        if(Type==Gap){Area.Serialize(w);Utility.Serialize(w);}
    }
    public void Deserialize<R>(R r) where R:IReader {
        r.Read(out Type);r.Read(out Index);r.Read(out Group);r.Read(out Item);
        if(Type==Path){r.Read(out A);r.Read(out B);}
        if(Type==Object)r.Read(out Position);
        if(Type==Row||Type==Path||Type==Panel||Type==Edited) Shape.Deserialize(r);
        if(Type==Row||Type==Edited||Type==Gap) Prior.Deserialize(r);
        if(Type==Gap||Type==Edited) Original.Deserialize(r);
        if(Type==Gap){Area.Deserialize(r);Utility.Deserialize(r);}
    }
 }
 internal sealed partial class Site {
    internal bool FromArchive;
    internal JObject FrozenPlan => construction.plan;
    internal JArray SurveyCopy(string key) {
        var copy=new JArray(survey.Take(3));copy[0]=key;return copy;
    }
    internal byte[] ExportArchive(Entity site) {
        var proof=new List<ParkProof>();
        var names=new JArray();
        var snap=(JArray)survey.DeepClone();
        var rows=(JArray)snap[2][2];
        var gaps=new Dictionary<Entity,int>();
        for(int i=0;i<rows.Count;i++){
            var row=rows[i];int tag=(int)row[0];if(tag!=11&&tag!=12)continue;
            var e=new Entity{Index=(int)row[1],Version=(int)row[4]};
            var f=new ParkProof{Type=ParkProof.Panel,Item=e,Index=i};
            if(openings.TryGetValue(e,out var gap)){
                gaps.Add(e,i);
                f.Type=ParkProof.Gap;f.Item=Entity.Null;f.Prior=gap.curve;
                f.Original=gap.lane;f.Area=gap.area;f.Utility=gap.utility;
                if(!ps.TryGetPrefab<PrefabBase>(gap.asset.m_Prefab,out var asset))throw new Exception("Missing panel asset");
                f.Group=names.Count; names.Add(asset.name);
            }else{
                f.Shape=Get<Curve>(e);
                if(changedRails.TryGetValue(e,out var change)){
                    f.Type=ParkProof.Edited;f.Prior=change.curve;f.Original=change.lane;
                }
            }
            for(int j=0;j<4;j++){rows[i+j][1]=0;rows[i+j][4]=0;}
            proof.Add(f);i+=3;
        }
        for(int i=0;i<beforeRails.Length;i++){
            var h=beforeRails[i];
            proof.Add(new ParkProof{Type=ParkProof.Row,Index=i,Shape=new Curve{m_Bezier=h.Incoming},Prior=new Curve{m_Bezier=h.Outgoing}});
            foreach(var e in h.Replacements){
                bool gap=gaps.TryGetValue(e,out int index);
                proof.Add(new ParkProof{Type=ParkProof.Slot,Index=gap?index:-1,Group=i,Item=gap?Entity.Null:e});
            }
        }
        foreach(var e in ownedPaths){
            var path=builtPaths[e];
            if(priorNodes.Contains(path.ends.m_Start)||priorNodes.Contains(path.ends.m_End))
                throw new Exception("Construction touched a pre-existing junction");
            proof.Add(new ParkProof{Type=ParkProof.Path,Item=e,A=path.ends.m_Start,B=path.ends.m_End,Shape=path.shape});
        }
        foreach(var e in made.Concat(seats).Append(park)){
            proof.Add(new ParkProof{Type=ParkProof.Object,Item=e,Position=Get<Transform>(e).m_Position,Index=names.Count});
            names.Add(Asset(e));
        }
        var data=new JObject{{"slot",layout.Key},{"plan",construction.plan.DeepClone()},{"survey",snap},{"names",names},{"proof",proof.Count}};
        var bytes=ParkCodec.Pack(data.ToString(Newtonsoft.Json.Formatting.None));
        var buffer=M.AddBuffer<ParkProof>(site);
        foreach(var f in proof)buffer.Add(f);
        return bytes;
    }
    internal void ImportArchive(Entity site,JObject data,ParkMember[] members) {
        FromArchive=true;
        if((int)data["plan"]["kind"]!=(int)data["plan"]["draft"]["kind"])
            throw new Exception("Wrong park template");
        survey=(JArray)data["survey"];
        construction=new Design{plan=(JObject)data["plan"]};
        var names=data["names"];
        var rows=survey[2][2];
        var byIndex=new Dictionary<int,Entity>();
        var before=new List<Hold>();var after=new List<Hold>();
        var objects=new Dictionary<Entity,ParkProof>();
        var proof=M.GetBuffer<ParkProof>(site,true);
        if(proof.Length!=(int)data["proof"])throw new Exception("Truncated inventory");
        foreach(var f in proof){
            var e=f.Item;
            switch(f.Type){
              case ParkProof.Gap:
              case ParkProof.Panel:
              case ParkProof.Edited:
                if(f.Type==ParkProof.Gap){
                    // Negative tokens exist only in memory. They are replaced before writing the live hold list.
                    e=new Entity{Index=-1-f.Index,Version=1};
                    var asset=Lookup<PrefabBase>((string)names[f.Group]);
                    if(asset==Entity.Null)throw new Exception("Fence asset missing");
                    openings.Add(e,(new PrefabRef(asset),f.Prior,f.Original,f.Area,f.Utility));
                    byIndex.Add(f.Index,e);cut.Add(e);
                }else{
                    if(!Live(e)||!Has<Curve>(e))throw new Exception("Fence missing");
                    if((int)rows[f.Index][0]==11) originalFence.Add(e,f.Shape.m_Bezier);
                    if(f.Type==ParkProof.Edited) changedRails.Add(e,(f.Prior,f.Original));
                }
                for(int j=0;j<4;j++){rows[f.Index+j][1]=e.Index;rows[f.Index+j][4]=e.Version;}
                break;
              case ParkProof.Row:
                if(f.Index!=before.Count)throw new Exception("Fence row order");
                var h=new Hold{Incoming=f.Shape.m_Bezier,Outgoing=f.Prior.m_Bezier};
                before.Add(h);after.Add(h);break;
              case ParkProof.Slot:
                var a=before[f.Group];var b=after[f.Group];
                if(f.Index<0){if(!Live(e))throw new Exception("Fence member missing");b.Replacements.Add(e);}
                else e=byIndex[f.Index];
                a.Replacements.Add(e);before[f.Group]=a;after[f.Group]=b;break;
              case ParkProof.Path:
                builtPaths.Add(e,(new Edge{m_Start=f.A,m_End=f.B},f.Shape));break;
              case ParkProof.Object:
                if(!Live(e)||Asset(e)!=(string)names[f.Index])throw new Exception("Object changed");
                objects.Add(e,f);break;
              default: throw new Exception("Unknown inventory type");
            }
        }
        beforeRails=before.ToArray();afterRails=after.ToArray();
        pathPrefab=Lookup<PrefabBase>("Pavement Path");
        foreach(var member in members){
            var e=member.Item;
            switch(member.Role){
              case ParkMember.Provider:park=e;pad=objects[e].Position;break;
              case ParkMember.FenceOwner:cutOwner=e;break;
              case ParkMember.Path:ownedPaths.Add(e);sections.Add(default);break;
              case ParkMember.Seat:seats.Add(e);ownSeats[e]=(Get<PrefabRef>(e).m_Prefab,objects[e].Position);break;
              case ParkMember.PlantOrLamp:made.Add(e);ownPlants[e]=(Get<PrefabRef>(e).m_Prefab,objects[e].Position);break;
            }
        }
        if(cut.Count==0||builtPaths.Count!=ownedPaths.Count||before.Count==0||MissingRails(rows,this)!=0)
            throw new Exception("Missing park restoration proof");
        tools=World.GetExistingSystemManaged<Game.Tools.ToolSystem>();
        tool=World.GetExistingSystemManaged<BuildToolSystem>();
        old=World.GetExistingSystemManaged<Game.Tools.DefaultToolSystem>();
        installed=passedChecks=resumed=true;stage=3;step=5;
        Progress="Saved park. Pause and disconnect external paths before editing";
    }
 }
}
