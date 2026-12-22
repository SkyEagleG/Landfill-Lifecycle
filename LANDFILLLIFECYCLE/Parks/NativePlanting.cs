// Landfill Lifecycle park adaptation, modified 2026-12-21. See NOTICE.md and LICENSE.
// GPL-3.0. Adapted 2026-12-21 from jackwrichards/placemaker 51b39d1
// BuildService.Emit.EmitObjectDefinition and NatureReserveLayer / ExtraLeisureLayers.
// See upstream credits to tomkpunkt, Ti4goc and KruemelGames.
using System;
using System.Linq;
using System.Collections.Generic;
using Game.Common;
using Game.Prefabs;
using Game.Tools;
using Unity.Entities;
using Unity.Collections;
using Unity.Mathematics;
using T=Game.Objects.Transform;
namespace LandfillParks514 {
 internal sealed partial class Site {
  int planted, cursor, batchStart, plantRetries, settleTicks;
  bool retryPlants;
  Entity[] trees, bushes, shelters, lamps;
  bool lighting;
  int lampCount,lightingStart;
  void AfterPathsAndPlants(){
    if(lampCount==0||lighting){StartProvider();return;}
    if(tools.activeTool!=old)throw new Exception("Tool busy before lighting");
    lighting=true;cursor=lightingStart;stage=6;frames=0;CheckCap();
    Progress="Installing park lighting";Log("PHASE lighting "+lampCount);tools.activeTool=tool;
  }
  bool LampClear(float3 pos){
    if(!lighting||ownedPaths.Count!=sections.Count||!math.all(math.isfinite(pos))||math.distance(pos.xz,pad.xz)<7)return false;
    float near=float.MaxValue;
    foreach(var l in sections){
      var d=l.b.xz-l.a.xz;
      near=math.min(near,math.distance(pos.xz,l.a.xz+d*math.saturate(math.dot(pos.xz-l.a.xz,d)/math.max(.0001f,math.lengthsq(d)))));
    }
    if(near<1.95f||near>4f)return false;
    foreach(var e in made)if(Live(e)&&math.distance(Get<T>(e).m_Position.xz,pos.xz)<2)return false;
    foreach(var q in construction.plan["seats"])if(math.distance(new float2((float)q[0],(float)q[2]),pos.xz)<3)return false;
    return pending.All(v=>math.distance(v.pos.xz,pos.xz)>=10f);
  }
  readonly List<(int i,Entity prefab,float3 pos)> pending=new List<(int,Entity,float3)>();
  readonly Dictionary<int,Entity> matches=new Dictionary<int,Entity>();
  int[] order;
  string Kind(int i)=>(string)construction.plan["items"][i][1];
  void PreparePalette(){
    int habitat=(int)construction.plan["draft"]["habitat"];
    var assets=new Dictionary<string,Entity>();
    using var all=ListOf(typeof(ObjectData),typeof(PrefabData));
    foreach(var e in all){
      if(!ps.TryGetPrefab<ObjectPrefab>(e,out var p)||p==null||!Get<ObjectData>(e).m_Archetype.Valid)continue;
      assets[p.name.Replace(" ","")]=e;
    }
    Entity[] Resolve(string ids,bool tree=false){
      var names=ids.Split(' ').Where(n=>assets.ContainsKey(n)&&(!tree||Has<TreeData>(assets[n]))).ToArray();
      Log("PALETTE "+string.Join(",",names));return names.Select(n=>assets[n]).ToArray();
    }
    trees=Resolve(!ReservePlan?"OakTree01 EU_ChestnutTree01 NA_LindenTree01 BirchTree01":
      habitat==1?"BirchTree01 PineTree01 BirchTree01":habitat==2?"OakTree01 EuropeanSpruce01 EU_AlderTree01 NA_HickoryTree01 OakTree01":
      "OakTree01 EU_ChestnutTree01 NA_LindenTree01 SpruceTree01 BirchTree01",true);
    bushes=Resolve(!ReservePlan?"GreenBushWild01 GreenBushWildAdult01 FlowerBushWild01 FlowerBushWild02":
      habitat==1?"FlowerBushWild01 FlowerBushWild02 FlowerBushWildElderly01 GreenBushWildChild01":
      "GreenBushWild01 GreenBushWild02 GreenBushWildAdult01 GreenBushWildElderly01");
    shelters=Resolve("CampgroundShelter02 CampgroundShelter01");
    // Placemaker AssetCuration park lamp families. Never substitute traffic or road poles.
    lamps=assets.Where(a=>new[]{"LightpolePark0","EU_LightpolePark0","NA_LightpolePark0"}.Any(n=>a.Key.StartsWith(n,StringComparison.OrdinalIgnoreCase))
       &&Has<ObjectGeometryData>(a.Value)&&!Has<TreeData>(a.Value)&&!Has<BuildingData>(a.Value))
       .OrderBy(a=>a.Key,StringComparer.Ordinal).Select(a=>a.Value).ToArray();
    order=Enumerable.Range(0,construction.plan["items"].Count()).OrderBy(i=>Kind(i)=="light"?3:Kind(i)=="sapling"?0:Kind(i)=="fixture"?2:1).ToArray();
    lampCount=order.Count(i=>Kind(i)=="light");lightingStart=order.Length-lampCount;
    Log("LIGHTS planned="+lampCount+" assets="+lamps.Length+" "+string.Join(",",assets.Where(a=>lamps.Contains(a.Value)).Select(a=>a.Key)));
    if(lampCount>64||lampCount>0&&lamps.Length==0)throw new Exception("Park lamp unavailable. Select None for lighting.");
    made.AddRange(Enumerable.Repeat(Entity.Null,order.Length));
    if(order.Any(i=>Kind(i)=="sapling")&&trees.Length==0)throw new Exception("No requested tree species available");
  }
  void StartProvider(){
    Progress="Installing park companion";CheckCap();Log("PHASE companion and furnishings");step=4;stage=2;frames=0;
  }
  void StartPlanting(){
    if(tools.activeTool!=old)throw new Exception("Tool busy");
    Progress="Starting habitat";CheckCap();Log("PHASE habitat");stage=6;frames=0;tools.activeTool=tool;
  }
  void EmitPlants(){
    Progress=lighting?"Installing lamps "+(cursor-lightingStart)+" / "+lampCount:"Planting and props "+cursor+" / "+lightingStart;Ground();pending.Clear();matches.Clear();batchStart=cursor;
    while(cursor<(lighting?order.Length:lightingStart)&&cursor-batchStart<(lighting?4:24)&&Kind(order[cursor])==Kind(order[batchStart])){
      int i=order[cursor++];var item=construction.plan["items"][i];string kind=Kind(i);
      var pool=kind=="light"?lamps:kind=="sapling"?trees:kind=="fixture"?shelters:bushes;
      if(pool.Length==0)continue;
      uint seed=math.hash(new uint2(514u,(uint)i+1));
      var p=pool[kind=="light"?0u:seed%(uint)pool.Length];var pos=Snap(new float3((float)item[2],(float)item[3],(float)item[4]));
      if(kind=="light"&&!LampClear(pos))throw new Exception("Lamp footprint changed. Reload without saving");
      var rot=quaternion.RotateY((seed&65535)*(.0000958738f));
      var def=M.CreateEntity();
      Put(def,new CreationDefinition{m_Prefab=p,m_RandomSeed=(int)seed});
      Put(def,new Updated());
      Put(def,new ObjectDefinition{m_Position=pos,m_LocalPosition=pos,m_Rotation=rot,m_LocalRotation=rot,
        m_Scale=new float3(1),m_Intensity=1,m_Age=kind=="sapling"?0f:.425f,m_Probability=100,m_PrefabSubIndex=-1,m_ParentMesh=-1});
      pending.Add((i,p,pos));
    }
  }

  bool LookoutClear(int index,float3 pos){
    float3 VItem(Newtonsoft.Json.Linq.JToken q)=>new float3((float)q[2],(float)q[3],(float)q[4]);
    var item=construction.plan["items"][index];
    if(!ReservePlan||(string)item[0]!="lookout"||math.distance(pos,VItem(item))>.2f)return false;
    var grid=survey[2][1];int n=0;
    foreach(var c in survey[2][3]){
      float2 x=new float2((float)c[0]/(float)grid[0]-(float)grid[3],(float)c[1]/(float)grid[2]-(float)grid[4]);
      if(math.distance(x,pos.xz)>5)continue;
      if((int)c[3]!=0||math.abs((float)c[2]/(float)grid[1]-(float)grid[5]-pos.y)>.2f)return false;n++;
    }
    if(n<5||math.distance(pad.xz,pos.xz)<8)return false;
    foreach(var l in sections){
      var d=l.b.xz-l.a.xz;
      if(math.distance(pos.xz,l.a.xz+d*math.saturate(math.dot(pos.xz-l.a.xz,d)/math.max(.0001f,math.lengthsq(d))))<5)return false;
    }
    foreach(var e in made)if(Live(e)&&math.distance(Get<T>(e).m_Position.xz,pos.xz)<5)return false;
    Log("LOOKOUT checked level cells="+n+" at "+pos);return true;
  }
  // Placemaker GroupRegistrySystem and BuildService.Audit. Update only our actual committed entities.
  readonly Dictionary<Entity,(Entity prefab,float3 pos)> ownPlants=new Dictionary<Entity,(Entity,float3)>();
  // Adapted from Placemaker 51b39d1 BuildService.Audit.RestoreSearchMask (GPL-3.0).
  // One dependency barrier per batch. Preserve non-layer bits, never insert foreign objects.
  readonly Dictionary<Entity,(Entity prefab,float3 pos)> ownSeats=new Dictionary<Entity,(Entity,float3)>();
  int SyncMasks(bool verify){
    var search=World.GetExistingSystemManaged<Game.Objects.SearchSystem>();
    var tree=search.GetStaticSearchTree(false,out var deps);deps.Complete();
    int fixedCount=0,verified=0;
    try{
      foreach(var pair in ownPlants.Concat(ownSeats)){
        var e=pair.Key;var p=pair.Value.prefab;
        if(!Live(e)||Has<Hidden>(e)||Has<Overridden>(e)||!Has<PrefabRef>(e)||Get<PrefabRef>(e).m_Prefab!=p||
            !Has<T>(e)||math.distance(Get<T>(e).m_Position.xz,pair.Value.pos.xz)>.05f||
            !Has<ObjectGeometryData>(p)||!tree.TryGet(e,out var bounds))continue;
        var bits=BoundsMask.NotOverridden|BoundsMask.AllLayers;
        var desired=BoundsMask.NotOverridden|Game.Common.CommonUtils.GetBoundsMask(Get<ObjectGeometryData>(p).m_Layers);
        if((bounds.m_Mask&bits)==desired){verified++;continue;}
        if(verify)continue;
        bounds.m_Mask=(bounds.m_Mask&~bits)|desired;
        tree.Update(e,bounds);fixedCount++;
      }
    }finally{search.AddStaticSearchTreeWriter(default);}
    if(verify||fixedCount>0)Log($"MASK repaired={fixedCount} verified={verified} tracked={ownPlants.Count+ownSeats.Count}");
    return verified;
  }

  // PreCullingSystem normally recalculates the visible layers only on Updated.
  // Avoid resubmitting the site for overlap processing. Keep other flags intact.
  void CheckRender(bool repair){
    int masked=0,ok=0,passed=0,count=0;
    float min=9999,max=-9999;
    foreach(var pair in ownPlants.Concat(ownSeats)){
      var e=pair.Key;var p=pair.Value.prefab;
      if(!Live(e)||Has<Hidden>(e)||Has<Overridden>(e)||!Has<PrefabRef>(e)||Get<PrefabRef>(e).m_Prefab!=p||
        !Has<T>(e)||math.distance(Get<T>(e).m_Position.xz,pair.Value.pos.xz)>.05f||
        !Has<ObjectGeometryData>(p)||!Has<Game.Rendering.CullingInfo>(e))continue;
      var c=Get<Game.Rendering.CullingInfo>(e);
      float dy=Get<T>(e).m_Position.y-pair.Value.pos.y;
      min=math.min(min,dy);max=math.max(max,dy);
      count++;
      var layers=Game.Common.CommonUtils.GetBoundsMask(Get<ObjectGeometryData>(p).m_Layers)&BoundsMask.AllLayers;
      if((c.m_Mask&layers)!=0)ok++;
      else if(layers!=0){
        masked++;
        if(repair){c.m_Mask|=layers;Put(e,c);Put(e,new BatchesUpdated());}
      }
      if(c.m_PassedCulling!=0)passed++;
      if(!repair&&(count==1||count==ownPlants.Count)){
        using var types=M.GetComponentTypes(e,Allocator.Temp);
        Log($"SAMPLE {e} {Asset(e)} pos={Get<T>(e).m_Position} mask={c.m_Mask} lod={c.m_MinLod} bounds={c.m_Bounds.min}..{c.m_Bounds.max} index={c.m_CullingIndex} "+string.Join(",",types.ToArray().Select(x=>x.GetManagedType().Name)));
      }
    }
    if(!repair){
      foreach(var group in made.Select((v,i)=>(v,i)).Where(y=>Live(y.v)).GroupBy(y=>Kind(y.i))){
        int seen=group.Count(y=>Has<Game.Rendering.CullingInfo>(y.v)&&Get<Game.Rendering.CullingInfo>(y.v).m_PassedCulling!=0);
        Log($"DRAW kind={group.Key} count={group.Count()} passed={seen} overridden={group.Count(y=>Has<Overridden>(y.v))} hidden={group.Count(y=>Has<Hidden>(y.v))}");
      }
    }
    if(!repair||masked>0)Log($"RENDER repair={repair} tracked={count} masked={masked} ready={ok} passed={passed} heightDelta={min}..{max}");
  }
  readonly HashSet<Entity> refreshed=new HashSet<Entity>();
  void CheckPlantCopies(){
    using var query=M.CreateEntityQuery(typeof(Temp),typeof(PrefabRef),typeof(T));
    using var list=query.ToEntityArray(Allocator.Temp);
    foreach(var e in list){
      var t=Get<Temp>(e);var o=t.m_Original;
      if(t.m_Flags!=TempFlags.Select||!ownPlants.TryGetValue(o,out var spec)||!Live(o)||!Has<Hidden>(o)||Has<Deleted>(e)||
        Get<PrefabRef>(e).m_Prefab!=spec.prefab||math.distance(Get<T>(e).m_Position,spec.pos)>.05f||
        !Has<PrefabRef>(o)||Get<PrefabRef>(o).m_Prefab!=spec.prefab||!Has<T>(o)||math.distance(Get<T>(o).m_Position,spec.pos)>.05f)continue;
      if(!Has<Hidden>(e)&&Has<Overridden>(e)){M.RemoveComponent<Overridden>(e);Put(e,new BatchesUpdated());Log("SELECTION plant copy restored "+o);}
      else if(Has<Hidden>(e)&&!Has<Overridden>(o)){M.RemoveComponent<Hidden>(o);Put(o,new BatchesUpdated());Log("SELECTION plant restored "+o);}
    }
  }
  int visibilityTimer;
  bool refreshPending;
  // Register exact committed definitions before culling instead of waiting for the batch timer.
  // Live excludes deleted entities and all native tool previews.
  void RegisterCommitted(){
    foreach(var pair in matches){
      var e=pair.Value;
      if(!Live(e)||Has<Hidden>(e)||ownPlants.ContainsKey(e)||!Has<PrefabRef>(e)||!Has<T>(e))continue;
      var spec=pending.Single(v=>v.i==pair.Key);
      if(Get<PrefabRef>(e).m_Prefab!=spec.prefab||math.distance(Get<T>(e).m_Position.xz,spec.pos.xz)>.05f)continue;
      ownPlants[e]=(spec.prefab,spec.pos);made[pair.Key]=e;if(Kind(pair.Key)=="fixture")actualFixture=true;
    }
  }
  internal void BeforeCamera(){
    if(dead||stage<=0)return;
    if(stage==6&&frames>=12&&!retryPlants&&matches.Count!=0&&Allowed()){
      int before=ownPlants.Count;
      RegisterCommitted();
      if(ownPlants.Count>before){Log($"EARLY frame={frames} tracked={ownPlants.Count}");Reveal();}
    }
    if(resumed&&tools.activeTool is DefaultToolSystem&&++visibilityTimer%10==0&&Allowed()){
      if(ownPlants.Keys.Any(e=>Live(e)&&Has<Hidden>(e)))CheckPlantCopies();
      if(ownPlants.Keys.Any(e=>Live(e)&&Has<Overridden>(e)))Reveal(true);
    }
    // During construction a new network or storage-area update can mask committed trees again.
    // Poll only tracked entities while building. Never change unrelated objects or temporary previews.
    if(!refreshPending){
      if(resumed||ownPlants.Count==0||++visibilityTimer%4!=0||!Allowed())return;
      if(!ownPlants.Keys.Any(e=>Live(e)&&Has<Overridden>(e)))return;
      Log("RECHECK stage="+stage+" planted="+ownPlants.Count);
    }
    refreshPending=false;
    if(!Allowed())return;
    Reveal(true);
  }

  void Reveal(bool camera=false){
    int restored=0;
    foreach(var pair in ownPlants.Concat(ownSeats)){
      var e=pair.Key;
      if(!Live(e)||Has<Hidden>(e)||!Has<Overridden>(e)||!Has<PrefabRef>(e)||!Has<T>(e)||
        Get<PrefabRef>(e).m_Prefab!=pair.Value.prefab||math.distance(Get<T>(e).m_Position.xz,pair.Value.pos.xz)>.05f)continue;
      M.RemoveComponent<Overridden>(e);Put(e,new BatchesUpdated());restored++;
      // Register geometry once. Recheck later overlap masks before the camera renders.
      if(!camera&&refreshed.Add(e)){Put(e,new Updated());refreshPending=true;}
    }
    SyncMasks(false);CheckRender(true);
    if(restored>0)Log("REVEAL restored="+restored+" owned="+ownPlants.Count);
  }
  // Default selection also creates auxiliary previews without the Select flag.
  // Clear them through the active tool before any definitions are emitted.
  bool PreviewCleared(string phase){
    if(!(old is DefaultToolSystem)||tools.activeTool!=tool)throw new Exception("Tool busy");
    using var preview=M.CreateEntityQuery(typeof(Temp));
    if(!preview.IsEmptyIgnoreFilter){
      if(++settleTicks>120)throw new Exception("Another preview still active");
      if(settleTicks==1)Log($"WAIT {phase} cursor={cursor} temps={preview.CalculateEntityCount()}");
      if(settleTicks%5==1)tool.Requested=ApplyMode.Clear;
      frames=3;return false;
    }
    if(settleTicks>0)Log($"READY {phase} cursor={cursor} waited={settleTicks}");
    settleTicks=0;return true;
  }
  void PlantStep(){
    if(!Allowed()||tools.activeTool!=tool)throw new Exception("Plant tool changed");
    if(!lighting&&lightingStart==0){Release();stage=7;frames=0;return;}
    if(frames==4){
      if(!PreviewCleared("plants"))return;
      retryPlants=false;EmitPlants();
    }
    if(frames==12){
      bool safe=!tool.OriginalDeleted;
      using var q=M.CreateEntityQuery(typeof(Temp));
      using var temp=q.ToEntityArray(Allocator.Temp);
      var icons=new List<Entity>();
      foreach(var e in temp){
        if(Has<Game.Notifications.Icon>(e)){icons.Add(e);continue;}
        if(!Has<PrefabRef>(e)){safe=false;break;}
        var src=Get<Temp>(e);
        if(batchStart==0&&matches.Count<2)Log($"PLANT_CHECK entity={e} original={src.m_Original} flags={src.m_Flags} hidden={Has<Hidden>(e)} deleted={Has<Deleted>(e)} transform={Has<T>(e)} tree={Has<Game.Objects.Tree>(e)}");
        if(src.m_Original!=Entity.Null||!Has<T>(e)||Has<Deleted>(e)||Has<Hidden>(e)){safe=false;break;}
        var p=Get<PrefabRef>(e).m_Prefab;var pos=Get<T>(e).m_Position;
        var match=pending.Where(v=>v.prefab==p&&math.distance(pos.xz,v.pos.xz)<.05f).ToArray();
        if(match.Length!=1||matches.ContainsKey(match[0].i)){safe=false;break;}
        matches.Add(match[0].i,e);
      }
      var overlaps=new HashSet<Entity>();
      foreach(var icon in icons){
        if(!Has<Owner>(icon)||!Has<PrefabRef>(icon)){safe=false;break;}
        var owner=Get<Owner>(icon).m_Owner;var p=Get<PrefabRef>(icon).m_Prefab;
        if(!matches.ContainsValue(owner)||!Has<ToolErrorData>(p)||Get<ToolErrorData>(p).m_Error.ToString()!="OverlapExisting"){safe=false;break;}
        overlaps.Add(owner);
      }
      // Private trial only. Reject foreign originals, unplanned positions, modified roads,
      // unsupported errors, and unverified furnishings. Never remove an error from the world.
      bool reviewed=Allowed()&&overlaps.Count>0&&pending.All(v=>Kind(v.i)!="fixture"||LookoutClear(v.i,v.pos))&&
        matches.Values.All(e=>!Has<Error>(e)||overlaps.Contains(e));
      bool accept=safe&&matches.Count>0&&matches.Count==pending.Count&&(tool.AllowApply||reviewed);
      if(batchStart==0)Log($"OWN icons={icons.Count} matchedOverlaps={overlaps.Count} reviewed={reviewed}");
      Log($"BATCH start={batchStart} requested={pending.Count} observed={temp.Length} matched={matches.Count} safe={safe} vanilla={tool.AllowApply} apply={accept}");
      plantCommitPending=accept;
      tool.Requested=accept?ApplyMode.Apply:ApplyMode.Clear;
      if(!accept){retryPlants=true;matches.Clear();}
    }
    if(frames<24)return;
    if(retryPlants){
      if(++plantRetries>3)throw new Exception("Plant batch rejected at "+batchStart);
      cursor=batchStart;frames=0;Log($"RETRY plants cursor={cursor} attempt={plantRetries}");return;
    }
    plantRetries=0;
    RegisterCommitted();
    if(matches.Any(x=>made[x.Key]!=x.Value||!Live(x.Value)))throw new Exception("Committed placement missing at "+batchStart);
    plantCommitPending=false;Reveal();if(cursor<(lighting?order.Length:lightingStart)){frames=0;return;}
    planted=cursor;Release();CheckCap();
    int live=made.Count(Live);
    Log($"PLANTED live={live} planned={planted} saplings={made.Where((e,i)=>Kind(i)=="sapling"&&Live(e)).Count()}");
    stage=7;frames=0;
  }
 }
}




