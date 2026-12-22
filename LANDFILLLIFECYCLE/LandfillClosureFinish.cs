using System;
using System.Collections.Generic;
using Colossal.Serialization.Entities;
using Game.Common;
using Game.Tools;
using Game.Areas;
using Game.Net;
using Game.Pathfind;
using Game.Prefabs;
using Game.Rendering;
using Game.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    public struct LandfillRailStyle : IComponentData, ISerializable
    {
        internal Entity Original, Style;
        public void Serialize<T>(T w) where T:IWriter {w.Write(Original);w.Write(Style);}
        public void Deserialize<T>(T r) where T:IReader {r.Read(out Original);r.Read(out Style);}
    }

    public struct LandfillWoodFacing : IComponentData, ISerializable
    {
        public int ColorState;
        public void Serialize<T>(T w) where T:IWriter => w.Write(ColorState);
        public void Deserialize<T>(T r) where T:IReader => r.Read(out ColorState);
    }

    public struct LandfillOriginalRailColor : IBufferElementData, ISerializable
    {
        public CustomMeshColor Value;
        public void Serialize<T>(T w) where T:IWriter => Value.Serialize(w);
        public void Deserialize<T>(T r) where T:IReader => Value.Deserialize(r);
    }
    public partial class LandfillSurfacePrototype
    {
        private int PreserveRailTint(Entity lane)
        {
            if(!EM.HasBuffer<CustomMeshColor>(lane))return 1;
            int state=EM.IsComponentEnabled<CustomMeshColor>(lane)?2:3;
            if(EM.GetBuffer<CustomMeshColor>(lane,true).Length==0)return state;
            if(!EM.HasBuffer<LandfillOriginalRailColor>(lane)){
                var snapshot=EM.AddBuffer<LandfillOriginalRailColor>(lane);
                foreach(var value in EM.GetBuffer<CustomMeshColor>(lane,true))
                    snapshot.Add(new LandfillOriginalRailColor{Value=value});
            }
            return state;
        }
        private void FaceWood(Entity lane,bool wood)
        {
            bool flipped=EM.HasComponent<LandfillWoodFacing>(lane);
            if(flipped && wood)
            {
                var tag=EM.GetComponentData<LandfillWoodFacing>(lane);
                if(tag.ColorState%10==0)tag.ColorState=PreserveRailTint(lane);
                var existingTint=EM.HasBuffer<CustomMeshColor>(lane)?EM.GetBuffer<CustomMeshColor>(lane):EM.AddBuffer<CustomMeshColor>(lane);
                existingTint.Clear();
                existingTint.Add(WoodTint());
                EM.SetComponentEnabled<CustomMeshColor>(lane,true);
                tag.ColorState=10+tag.ColorState%10;
                EM.SetComponentData(lane,tag);
            }
            if(flipped==wood || !EM.HasComponent<Curve>(lane)||!EM.HasComponent<Game.Net.Lane>(lane)) return;
            var curve=EM.GetComponentData<Curve>(lane);
            var b=curve.m_Bezier;
            curve.m_Bezier=new Colossal.Mathematics.Bezier4x3(b.d,b.c,b.b,b.a);
            var path=EM.GetComponentData<Game.Net.Lane>(lane);
            var start=path.m_StartNode;
            path.m_StartNode=path.m_EndNode;
            path.m_EndNode=start;
            if(wood)
            {
                // Preserve existing authored colours. Record whether we created the buffer.
                bool exists=EM.HasBuffer<CustomMeshColor>(lane);
                int state=PreserveRailTint(lane);
                if(state!=0)
                {
                    var buffer=exists?EM.GetBuffer<CustomMeshColor>(lane):EM.AddBuffer<CustomMeshColor>(lane);
                    buffer.Clear();
                    buffer.Add(WoodTint());
                    state+=10;
                    EM.SetComponentEnabled<CustomMeshColor>(lane,true);
                }
                EM.AddComponentData(lane,new LandfillWoodFacing{ColorState=state});
            }
            else
            {
                int state=EM.GetComponentData<LandfillWoodFacing>(lane).ColorState%10;
                if(state!=0 && EM.HasBuffer<CustomMeshColor>(lane))
                {
                    if(state==1) EM.RemoveComponent<CustomMeshColor>(lane);
                    else {
                        var buffer=EM.GetBuffer<CustomMeshColor>(lane);
                        buffer.Clear();
                        if(EM.HasBuffer<LandfillOriginalRailColor>(lane)){
                            foreach(var saved in EM.GetBuffer<LandfillOriginalRailColor>(lane,true))buffer.Add(saved.Value);
                            EM.RemoveComponent<LandfillOriginalRailColor>(lane);
                        }
                        EM.SetComponentEnabled<CustomMeshColor>(lane,state==2);
                    }
                }
                EM.RemoveComponent<LandfillWoodFacing>(lane);
            }
            EM.SetComponentData(lane,curve);
            EM.SetComponentData(lane,path);
        }
        private static CustomMeshColor WoodTint()
        {
            // The timber material already darkens the tint. Avoid a second gamma conversion.
            var colors=ColorSet.white;
            colors.m_Channel0=new UnityEngine.Color(.82f,.64f,.48f,1f);
            colors.m_Channel1=colors.m_Channel0;
            colors.m_Channel2=colors.m_Channel0;
            return new CustomMeshColor{m_ColorSet=colors};
        }
        private bool NeedsWoodTint(Entity lane)
        {
            if(!EM.HasComponent<LandfillWoodFacing>(lane))return false;
            int state=EM.GetComponentData<LandfillWoodFacing>(lane).ColorState;
            if(state%10==0)return true;
            if(state<10 || !EM.HasBuffer<CustomMeshColor>(lane) ||
                !EM.IsComponentEnabled<CustomMeshColor>(lane))return true;
            var colors=EM.GetBuffer<CustomMeshColor>(lane,true);
            return colors.Length!=1 || !colors[0].m_ColorSet.Equals(WoodTint().m_ColorSet);
        }
        // Stable IDs are saved independently of the exterior/crest geometry.
        // Register new compatible area-lane assets here, never by enumeration order.
        internal static readonly Dictionary<int,string> ParkFenceTemplates=new Dictionary<int,string>{
            {8,"fenceresidentiallow"},{9,"fenceresidentialhigh"},{101,"fencecityparklow"},{102,"fencenaturelow"}
        };
        // Keep old saved choices 8 and 9. Template styles never share a development tool ID.
        internal static int TemplateFenceId(int kind)=>kind==0?101:kind==1?102:0;
        internal static bool IsTemplateFence(int id)=>id==101||id==102;
        internal void ApplyParkStyle(Entity site,int kind,bool restoring=false)
        {
            if(!Live(site)||!EM.HasComponent<LandfillPreparationProject>(site))return;
            var area=EM.GetComponentData<LandfillPreparationProject>(site).Area;
            if(!Live(area))return;
            bool saved=EM.HasComponent<ParkFenceChoice>(area);
            int prior=saved?EM.GetComponentData<ParkFenceChoice>(area).Id:EM.HasComponent<ParkLowRail>(area)?8:9;
            if(restoring&&!IsTemplateFence(prior))return;
            int id=restoring?(EM.HasComponent<ParkLowRail>(area)?8:9):TemplateFenceId(kind);
            var target=ResolveParkFence(id);
            if(target==Entity.Null){
                Mod.log.Warn($"PARK_FENCE_UNAVAILABLE area={area} requested={id} keeping current perimeter");return;
            }
            var lanes=new HashSet<Entity>();
            // Only change fully styled, site-owned panels. Gate cuts and saved curves stay untouched.
            foreach(var lane in ParkRails(area)){
                if(!Live(lane)||!EM.HasComponent<LandfillRailStyle>(lane))continue;
                if(!EM.HasComponent<LandfillWoodFacing>(lane)||!EM.HasComponent<Owner>(lane)||
                   EM.GetComponentData<Owner>(lane).m_Owner!=area||!EM.HasComponent<PrefabRef>(lane)||
                   !EM.HasComponent<Game.Net.AreaLane>(lane)||!EM.HasComponent<Game.Net.UtilityLane>(lane)||
                   EM.HasComponent<Game.Net.ConnectionLane>(lane)||EM.HasComponent<Game.Tools.Temp>(lane)||
                   EM.HasComponent<Game.Objects.Attached>(lane)||EM.HasComponent<Overridden>(lane)){
                    Mod.log.Warn($"PARK_FENCE_SKIPPED area={area} ineligible panel {lane}");return;
                }
                lanes.Add(lane);
            }
            if(lanes.Count==0){Mod.log.Warn($"PARK_FENCE_SKIPPED area={area} no styled lanes");return;}
            var original=new Dictionary<Entity,(PrefabRef prefab,LandfillRailStyle style)>();
            foreach(var e in lanes)original.Add(e,(EM.GetComponentData<PrefabRef>(e),EM.GetComponentData<LandfillRailStyle>(e)));
            try{
                SetClosureRail(area,target,lanes,true);
                foreach(var e in lanes)if(EM.GetComponentData<PrefabRef>(e).m_Prefab!=target)
                    throw new InvalidOperationException("Incomplete style change");
                var choice=new ParkFenceChoice{Id=id};
                if(saved)EM.SetComponentData(area,choice);else EM.AddComponentData(area,choice);
            }catch{
                foreach(var pair in original){
                    EM.SetComponentData(pair.Key,pair.Value.prefab);
                    EM.SetComponentData(pair.Key,pair.Value.style);
                    EM.AddComponent<BatchesUpdated>(pair.Key);
                }
                throw;
            }
            Mod.log.Info($"PARK_FENCE_STYLE area={area} template={kind} style={id} panels={lanes.Count}");
        }
        private Entity ResolveParkFence(int id)
        {
            if(!ParkFenceTemplates.TryGetValue(id,out var prefix))return Entity.Null;
            using var q=EM.CreateEntityQuery(ComponentType.ReadOnly<UtilityLaneData>(),ComponentType.ReadOnly<NetLaneArchetypeData>());
            using var lanes=q.ToEntityArray(Allocator.Temp);
            int best=0;
            Entity result=Entity.Null;
            foreach(var lane in lanes)
            {
                if(EM.GetComponentData<UtilityLaneData>(lane).m_UtilityTypes!=UtilityTypes.Fence ||
                    !m_Prefabs.TryGetPrefab<PrefabBase>(lane,out var asset)) continue;
                string name=asset.name.ToLowerInvariant();
                int rank=name==prefix+"01"?4:name==prefix+"lane01"?3:0;
                if(rank>0) Mod.log.Info($"RAIL_OPTION {lane} {asset.name}");
                if(rank>best){best=rank;result=lane;}
            }
            return result;
        }

        private HashSet<Entity> ParkRails(Entity area)
        {
            var list=new HashSet<Entity>();
            if(!Live(area)||!EM.HasComponent<PrefabRef>(area)) return list;
            if(EM.HasBuffer<ParkGuardPanel>(area))foreach(var guard in EM.GetBuffer<ParkGuardPanel>(area,true))list.Add(guard.Lane);
            if(EM.HasBuffer<LandfillCornerFenceHold>(area))
            foreach(var hold in EM.GetBuffer<LandfillCornerFenceHold>(area,true))
                foreach(var lane in hold.Replacements) list.Add(lane);
            var areaAsset=EM.GetComponentData<PrefabRef>(area).m_Prefab;
            if(EM.HasComponent<EnclosedAreaData>(areaAsset)&&EM.HasBuffer<Game.Net.SubLane>(area))
            {
                var border=EM.GetComponentData<EnclosedAreaData>(areaAsset).m_BorderLanePrefab;
                foreach(var sub in EM.GetBuffer<Game.Net.SubLane>(area,true))
                {
                    var lane=sub.m_SubLane;
                    if(!Live(lane)||!EM.HasComponent<PrefabRef>(lane)) continue;
                    if(EM.HasComponent<LandfillRailStyle>(lane) ||
                       (EM.GetComponentData<PrefabRef>(lane).m_Prefab==border &&
                        !EM.HasComponent<Game.Objects.Attached>(lane) &&
                        !EM.HasComponent<Hidden>(lane))) list.Add(lane);
                }
            }
            return list;
        }
        private void SetClosureRail(Entity area,Entity style,HashSet<Entity> selected=null,bool preserveGeometry=false)
        {
            if(style==Entity.Null && Live(area))RemoveGuardPanels(area);
            var list=selected??ParkRails(area);
            if(style==Entity.Null && Live(area)){
                if(EM.HasComponent<ParkLowRail>(area))EM.RemoveComponent<ParkLowRail>(area);
                if(EM.HasComponent<ParkFenceChoice>(area))EM.RemoveComponent<ParkFenceChoice>(area);
            }
            if(list.Count==0)return;
            var areaAsset=EM.GetComponentData<PrefabRef>(area).m_Prefab;
            var swaps=new List<(Entity lane,Entity from,Entity to)>();
            foreach(var lane in list)
            {
                if(!Live(lane)||!EM.HasComponent<Owner>(lane)||EM.GetComponentData<Owner>(lane).m_Owner!=area||
                    !EM.HasComponent<Game.Net.AreaLane>(lane)||!EM.HasComponent<Game.Net.UtilityLane>(lane)||
                    EM.HasComponent<Game.Net.ConnectionLane>(lane)||!EM.HasComponent<PrefabRef>(lane)||
                    EM.HasComponent<Game.Tools.Temp>(lane)) continue;
                var current=EM.GetComponentData<PrefabRef>(lane).m_Prefab;
                bool changed=EM.HasComponent<LandfillRailStyle>(lane);
                if(style==Entity.Null && !changed) continue;
                var tag=changed?EM.GetComponentData<LandfillRailStyle>(lane):new LandfillRailStyle{Original=current};
                // PrefabRef is resolved by the game on load. The two saved Entity
                // references in our style tag can still point at the previous assets.
                if(changed && style!=Entity.Null && EM.HasComponent<EnclosedAreaData>(areaAsset))
                {
                    var native=EM.GetComponentData<EnclosedAreaData>(areaAsset).m_BorderLanePrefab;
                    if(Fence(native) && Fence(current) && (tag.Style!=current || tag.Original!=native))
                    {
                        tag.Style=current;
                        tag.Original=native;
                        EM.SetComponentData(lane,tag);
                        Mod.log.Info($"RAIL_REBOUND area={area} lane={lane}");
                    }
                }
                var to=style==Entity.Null?tag.Original:style;
                if(changed && current!=tag.Style && current!=tag.Original || !Fence(current)||!Fence(to)) continue;
                if(swaps.Count==0 && lane==System.Linq.Enumerable.First(list) && m_Prefabs.TryGetPrefab<PrefabBase>(current,out var original))
                    Mod.log.Info($"CLOSURE_RAIL_SOURCE {original.name} alreadyTarget={current==to}");
                if(current!=to || (changed && (style==Entity.Null || !EM.HasComponent<LandfillWoodFacing>(lane) || NeedsWoodTint(lane)))) swaps.Add((lane,tag.Original,to));
            }
            var firstWood=new List<Entity>();
            foreach(var item in swaps)
            {
                bool styleOnly=style!=Entity.Null && EM.HasComponent<LandfillWoodFacing>(item.lane);
                if(!styleOnly && style!=Entity.Null && !EM.HasComponent<Game.Objects.Attached>(item.lane) &&
                    !EM.HasComponent<Overridden>(item.lane) && !EM.HasComponent<ParkRailSwap>(item.lane)){
                    var snapshot=new ParkRailSwap{Target=style};
                    bool fits=true;
                    if(EM.HasBuffer<CutRange>(item.lane)){
                        var cuts=EM.GetBuffer<CutRange>(item.lane,true);
                        fits=cuts.Length<=snapshot.Openings.Capacity;
                        // FaceWood reverses the curve on the first wood swap.
                        // Mirror each opening and keep the ranges in ascending order.
                        if(fits)for(int k=cuts.Length-1;k>=0;k--){
                            var t=cuts[k].m_CurveDelta;
                            snapshot.Openings.Add(new float2(1f-t.max,1f-t.min));
                        }
                    }
                    if(fits)EM.AddComponentData(item.lane,snapshot);
                }
                if(style==Entity.Null) {
                    RestoreParkRail(item.lane);
                    EM.RemoveComponent<LandfillRailStyle>(item.lane);
                }
                else if(EM.HasComponent<LandfillRailStyle>(item.lane))
                    EM.SetComponentData(item.lane,new LandfillRailStyle{Original=item.from,Style=item.to});
                else EM.AddComponentData(item.lane,new LandfillRailStyle{Original=item.from,Style=item.to});
                if(!styleOnly && style!=Entity.Null)firstWood.Add(item.lane);
                if(!preserveGeometry)FaceWood(item.lane,style!=Entity.Null);
                EM.SetComponentData(item.lane,new PrefabRef(item.to));
                // A wood-to-wood change has identical topology. Re-running
                // lane cutting here punched new openings along the low fence.
                if(!styleOnly)EM.AddComponent<Updated>(item.lane);
                EM.AddComponent<BatchesUpdated>(item.lane);
            }
            if(firstWood.Count>0)SeatExteriorPanels(area,firstWood);
            if(!preserveGeometry && style!=Entity.Null && swaps.Count>0)FitParkPanels(area,style,selected);
            Mod.log.Info($"CLOSURE_RAIL area={area} prefab={style} spans={swaps.Count}");
            bool Fence(Entity p)=>EM.HasComponent<NetLaneArchetypeData>(p)&&EM.HasComponent<UtilityLaneData>(p)&&
                EM.GetComponentData<UtilityLaneData>(p).m_UtilityTypes==UtilityTypes.Fence;
        }

        private void FinishClosedLandfill(Entity site,Entity area,Entity cover)
        {
            try {var wood=ResolveParkFence(9);if(wood!=Entity.Null) SetClosureRail(area,wood);else Mod.log.Warn("No verified tall wooden fence lane. Keeping existing rail.");}
            catch(Exception e){Mod.log.Warn("Closure fence: "+e.Message);}
            try {CaptureCapForParks(site,area);}
            catch(Exception e){Mod.log.Warn("Closure heights: "+e.Message);}
            try {JoinGrass(site,area,cover);}
            catch(Exception e){Mod.log.Warn("Grass union: "+e.Message);}
        }
    }
}
