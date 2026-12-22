using System;
using Colossal.Mathematics;
using Colossal.Serialization.Entities;
using Game;
using Game.Areas;
using Game.Common;
using Game.Net;
using Game.Pathfind;
using Game.Prefabs;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using ConnectionLane = Game.Net.ConnectionLane;
using SecondaryLane = Game.Net.SecondaryLane;
using SubLane = Game.Net.SubLane;
using UtilityLane = Game.Net.UtilityLane;

namespace LANDFILLLIFECYCLE
{
    // Owned by the storage area. A grading draft alone must never suppress stock.
    [InternalBufferCapacity(0)]
    public struct LandfillCornerFenceHold : IBufferElementData, ISerializable
    {
        internal Bezier4x3 Incoming, Outgoing;
        // Serialization remains count + lane IDs. Long graded returns can need more than 63 spans.
        internal FixedList4096Bytes<Entity> Replacements;

        public void Serialize<T>(T writer) where T : IWriter
        {
            // Keep the original save format. The game resolves native PrefabRef to a live
            // prefab after load, so a saved prefab entity is not a reliable identity here.
            writer.Write(Entity.Null);
            writer.Write(Incoming);
            writer.Write(Outgoing);
            writer.Write(Replacements.Length);
            foreach (Entity lane in Replacements) writer.Write(lane);
        }

        public void Deserialize<T>(T reader) where T : IReader
        {
            reader.Read(out Entity _);
            reader.Read(out Incoming);
            reader.Read(out Outgoing);
            reader.Read(out int count);
            Replacements.Clear();
            if ((count < 3 && (count != 1 || !SameFootprint(Incoming, Outgoing))) || count > Replacements.Capacity)
                throw new InvalidOperationException("Invalid corner fence replacement count.");
            for (int i = 0; i < count; i++)
            {
                reader.Read(out Entity lane);
                Replacements.Add(lane);
            }
        }

        internal static bool SameFootprint(Bezier4x3 first, Bezier4x3 second)
        {
            const float toleranceSquared = .0004f;
            return Near(first.a, second.a) && Near(first.b, second.b) && Near(first.c, second.c) && Near(first.d, second.d) ||
                Near(first.a, second.d) && Near(first.b, second.c) && Near(first.c, second.b) && Near(first.d, second.a);

            bool Near(float3 a, float3 b) => math.distancesq(a.xz, b.xz) <= toleranceSquared;
        }
    }

    // Only temporary borders created by the mod during grade restoration carry this tag.
    public struct LandfillResetBorder : IComponentData, ISerializable
    {
        internal Entity Area;
        public void Serialize<T>(T writer) where T:IWriter => writer.Write(Area);
        public void Deserialize<T>(T reader) where T:IReader => reader.Read(out Area);
    }

    // Evidence of a previously verified exact twin, never inferred from proximity.
    public struct LandfillFenceTwin : IComponentData, ISerializable
    {
        internal Entity Area;
        internal bool HadCuts;
        public void Serialize<T>(T writer) where T:IWriter { writer.Write(Area); writer.Write(HadCuts); }
        public void Deserialize<T>(T reader) where T:IReader { reader.Read(out Area); reader.Read(out HadCuts); }
    }

    // Keep the pre-swap openings for one render rebuild. Never clear access
    // cuts on native lanes or propagate a new prefab's automatic clipping.
    public struct ParkRailSwap : IComponentData
    {
        internal FixedList512Bytes<float2> Openings;
        internal Entity Target;
    }

    // OverrideSystem applies its decisions at barrier 5. Reconcile exactly the
    // changed lanes here, while Updated is still present for native culling.
    public sealed partial class LandfillFenceDisplaySystem : GameSystemBase
    {
        private int m_LastMaskCount,m_LastPairCount;
        private EntityQuery m_Work,m_Changed,m_Pairs,m_StyleSwaps;
        private readonly System.Collections.Generic.HashSet<Entity> m_ExtraMasks=new();
        protected override void OnCreate(){
            base.OnCreate();
            m_StyleSwaps=GetEntityQuery(ComponentType.ReadOnly<ParkRailSwap>(),ComponentType.ReadOnly<LandfillRailStyle>(),
                ComponentType.ReadOnly<PrefabRef>(),ComponentType.Exclude<Temp>(),ComponentType.Exclude<Deleted>());
            m_Pairs=GetEntityQuery(ComponentType.ReadOnly<LandfillFenceTwin>(),ComponentType.ReadOnly<Curve>(),
                ComponentType.ReadOnly<Owner>(),ComponentType.ReadOnly<PrefabRef>(),ComponentType.Exclude<Deleted>(),ComponentType.Exclude<Temp>());
            m_Work=GetEntityQuery(ComponentType.ReadOnly<LandfillWorkClip>(),ComponentType.ReadOnly<Curve>(),
                ComponentType.ReadOnly<Owner>(),ComponentType.ReadOnly<PrefabRef>(),
                ComponentType.Exclude<Deleted>(),ComponentType.Exclude<Temp>());
            m_Changed=GetEntityQuery(ComponentType.ReadOnly<Updated>(),ComponentType.ReadOnly<AreaLane>(),
                ComponentType.ReadOnly<Owner>(),ComponentType.ReadOnly<UtilityLane>(),ComponentType.Exclude<SecondaryLane>(),
                ComponentType.Exclude<ConnectionLane>(),ComponentType.Exclude<Deleted>(),ComponentType.Exclude<Temp>());
        }
        protected override void OnUpdate(){
            if(!m_StyleSwaps.IsEmptyIgnoreFilter){
                using var swaps=m_StyleSwaps.ToEntityArray(Allocator.Temp);
                int repaired=0;
                foreach(var lane in swaps){
                    var saved=EntityManager.GetComponentData<ParkRailSwap>(lane);
                    EntityManager.RemoveComponent<ParkRailSwap>(lane);
                    if(EntityManager.GetComponentData<PrefabRef>(lane).m_Prefab!=saved.Target)continue;
                    bool changed=EntityManager.HasComponent<Overridden>(lane);
                    if(changed)EntityManager.RemoveComponent<Overridden>(lane);
                    if(EntityManager.HasBuffer<CutRange>(lane)||saved.Openings.Length>0){
                        var cuts=EntityManager.HasBuffer<CutRange>(lane)?EntityManager.GetBuffer<CutRange>(lane):EntityManager.AddBuffer<CutRange>(lane);
                        bool different=cuts.Length!=saved.Openings.Length;
                        for(int i=0;!different&&i<cuts.Length;i++){
                            var t=cuts[i].m_CurveDelta;
                            different=t.min!=saved.Openings[i].x||t.max!=saved.Openings[i].y;
                        }
                        if(different){
                            cuts.Clear();
                            foreach(var t in saved.Openings)cuts.Add(new CutRange{m_CurveDelta=new Bounds1(t.x,t.y)});
                            changed=true;
                        }
                    }
                    if(changed){EntityManager.AddComponent<BatchesUpdated>(lane);repaired++;}
                }
                Mod.log.Info($"PARK_STYLE_REBUILD checked={swaps.Length} restoredOpenings={repaired}");
            }
            if(m_Work.IsEmptyIgnoreFilter && m_ExtraMasks.Count>0){
                foreach(var pair in m_ExtraMasks){
                    if(!EntityManager.Exists(pair)||EntityManager.HasComponent<Deleted>(pair))continue;
                    EntityManager.RemoveComponent<Overridden>(pair);
                    EntityManager.AddComponent<Updated>(pair);
                    EntityManager.AddComponent<BatchesUpdated>(pair);
                }
                m_ExtraMasks.Clear();
            }
            if(!m_Work.IsEmptyIgnoreFilter){
                using var work=m_Work.ToEntityArray(Allocator.Temp);
                using var pairs=m_Pairs.ToEntityArray(Allocator.Temp);
                int restored=0;
                foreach(var lane in work){
                    foreach(var extra in pairs){
                        if(EntityManager.HasComponent<Overridden>(extra)||
                           EntityManager.GetComponentData<Owner>(extra).m_Owner!=EntityManager.GetComponentData<Owner>(lane).m_Owner||
                           EntityManager.GetComponentData<PrefabRef>(extra).m_Prefab!=EntityManager.GetComponentData<PrefabRef>(lane).m_Prefab||
                           !LandfillCornerFenceHold.SameFootprint(EntityManager.GetComponentData<Curve>(extra).m_Bezier,
                               EntityManager.GetComponentData<Curve>(lane).m_Bezier))continue;
                        m_ExtraMasks.Add(extra);
                        EntityManager.AddComponent<Overridden>(extra);
                        EntityManager.AddComponent<Updated>(extra);
                        EntityManager.AddComponent<BatchesUpdated>(extra);
                        restored++;
                    }
                    if(EntityManager.HasComponent<Overridden>(lane))continue;
                    restored++;
                    EntityManager.AddComponent<Overridden>(lane);
                    EntityManager.AddComponent<Updated>(lane);
                    EntityManager.AddComponent<BatchesUpdated>(lane);
                }
                // Keep enforcing masks but log changes only, including after an idle interval.
                if(restored>0 && (restored!=m_LastMaskCount || pairs.Length!=m_LastPairCount))Mod.log.Info($"FENCE_WORK_AFTER_OVERRIDE restored={restored} pairs={pairs.Length}");
                m_LastMaskCount=restored; m_LastPairCount=pairs.Length;
            }
            if(m_Work.IsEmptyIgnoreFilter)m_LastMaskCount=0;
            if(m_Changed.IsEmptyIgnoreFilter)return;
            using var changes=m_Changed.ToEntityArray(Allocator.Temp);
            var areas=new System.Collections.Generic.HashSet<Entity>();
            foreach(var lane in changes){
                if(!EntityManager.HasComponent<Overridden>(lane)&&
                   (!EntityManager.HasBuffer<CutRange>(lane)||EntityManager.GetBuffer<CutRange>(lane,true).Length==0))continue;
                var area=EntityManager.GetComponentData<Owner>(lane).m_Owner;
                if(EntityManager.HasBuffer<LandfillCornerFenceHold>(area))areas.Add(area);
            }
            foreach(var area in areas)CheckRailSpans(area);
        }

        private void CheckRailSpans(Entity area)
        {
            if(EntityManager.HasComponent<Deleted>(area)||EntityManager.HasComponent<Temp>(area))return;
            using var affected=new NativeList<Entity>(Allocator.Temp);
            foreach(var route in EntityManager.GetBuffer<LandfillCornerFenceHold>(area,true))
            foreach(var lane in route.Replacements){
                if(!EntityManager.HasComponent<Updated>(lane)||!EntityManager.HasComponent<Owner>(lane)||
                    EntityManager.GetComponentData<Owner>(lane).m_Owner!=area||EntityManager.HasComponent<Temp>(lane)||
                    EntityManager.HasComponent<Deleted>(lane)||EntityManager.HasComponent<SecondaryLane>(lane)||
                    EntityManager.HasComponent<ConnectionLane>(lane))continue;
                if(EntityManager.HasComponent<Overridden>(lane)||(EntityManager.HasBuffer<CutRange>(lane)&&
                   EntityManager.GetBuffer<CutRange>(lane,true).Length>0))affected.Add(lane);
            }
            foreach(var lane in affected){
                EntityManager.RemoveComponent<Overridden>(lane);
                if(EntityManager.HasBuffer<CutRange>(lane))EntityManager.GetBuffer<CutRange>(lane).Clear();
                EntityManager.AddComponent<BatchesUpdated>(lane);
            }
            if(affected.Length>0)Mod.log.Info($"FENCE_AFTER_OVERRIDE area={area} restored={affected.Length}");
        }
    }

    public sealed partial class LandfillCornerFenceHoldSystem : GameSystemBase
    {
        private EntityQuery m_Areas, m_NewLanes, m_SelectionLanes, m_Unlisted, m_History;
        private EntityQuery m_ResetBorders;
        private EntityQuery m_Twins;
        private readonly System.Collections.Generic.HashSet<Entity> m_OffOutline = new();
        private readonly System.Collections.Generic.HashSet<Entity> m_ResetAreas = new();
        private int m_LastHeldCount = -1;
        private readonly System.Collections.Generic.List<(Entity extra, Entity native, Entity area, bool hadCuts)> m_Masked = new();
        private bool m_CheckSavedLanes = true;
        internal int SuppressedCount { get; private set; }

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Twins=GetEntityQuery(ComponentType.ReadOnly<LandfillFenceTwin>(),ComponentType.Exclude<Deleted>(),ComponentType.Exclude<Temp>());
            m_ResetBorders=GetEntityQuery(ComponentType.ReadOnly<LandfillResetBorder>(),ComponentType.ReadOnly<Owner>(),
                ComponentType.ReadOnly<Curve>(),ComponentType.ReadOnly<AreaLane>(),ComponentType.ReadOnly<PrefabRef>(),
                ComponentType.ReadOnly<UtilityLane>(),ComponentType.Exclude<ConnectionLane>(),
                ComponentType.Exclude<Deleted>(),ComponentType.Exclude<Temp>());
            m_Areas = GetEntityQuery(ComponentType.ReadOnly<LandfillCornerFenceHold>(), ComponentType.ReadOnly<Storage>(),
                ComponentType.ReadOnly<SubLane>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            m_NewLanes = GetEntityQuery(ComponentType.ReadOnly<Created>(), ComponentType.ReadOnly<AreaLane>(),
                ComponentType.ReadOnly<SecondaryLane>(), ComponentType.ReadOnly<Owner>(), ComponentType.ReadOnly<Curve>(),
                ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            m_LiveRailViews=GetEntityQuery(ComponentType.ReadOnly<AreaLane>(),ComponentType.ReadOnly<Owner>(),
                ComponentType.ReadOnly<Temp>(),ComponentType.Exclude<Deleted>());
            m_SelectionLanes = GetEntityQuery(new EntityQueryDesc {
                All=new[]{ComponentType.ReadOnly<AreaLane>(),ComponentType.ReadOnly<UtilityLane>(),
                    ComponentType.ReadOnly<Owner>(),ComponentType.ReadOnly<Curve>(),ComponentType.ReadOnly<Temp>()},
                Any=new[]{ComponentType.ReadOnly<Updated>(),ComponentType.ReadOnly<Created>()},
                None=new[]{ComponentType.ReadOnly<Deleted>()}
            });
            m_Unlisted=GetEntityQuery(ComponentType.ReadOnly<Owner>(),ComponentType.ReadOnly<UtilityLane>(),
                ComponentType.ReadOnly<Curve>(),ComponentType.ReadOnly<PrefabRef>(),ComponentType.Exclude<SecondaryLane>(),
                ComponentType.Exclude<Deleted>(),ComponentType.Exclude<Temp>(),ComponentType.Exclude<ConnectionLane>(),
                ComponentType.Exclude<Game.Objects.Attached>());
            m_History = GetEntityQuery(ComponentType.ReadOnly<LandfillPreparationProject>(),
                ComponentType.ReadOnly<LandfillGradeHistoryCell>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
        }

        protected override void OnGameLoadingComplete(Purpose purpose, GameMode mode)
        {
            m_CheckSavedLanes = purpose == Purpose.LoadGame && mode == GameMode.Game;
            m_Masked.Clear();
            m_OffOutline.Clear();
            m_ResetAreas.Clear();
            m_LastHeldCount=-1;
            SuppressedCount = 0;
        }

        private void RetireResetBorders()
        {
            if(m_ResetBorders.IsEmptyIgnoreFilter) return;
            using var copies=m_ResetBorders.ToEntityArray(Allocator.Temp);
            foreach(var copy in copies)
            {
                var em=EntityManager;
                var area=em.GetComponentData<LandfillResetBorder>(copy).Area;
                if(!m_ResetAreas.Contains(area) || em.GetComponentData<Owner>(copy).m_Owner!=area ||
                    !em.HasBuffer<Game.Areas.Node>(area) || !em.HasComponent<PrefabRef>(area)) continue;
                var prefab=em.GetComponentData<PrefabRef>(copy).m_Prefab;
                var lot=em.GetComponentData<PrefabRef>(area).m_Prefab;
                if(!em.HasComponent<EnclosedAreaData>(lot) || em.GetComponentData<EnclosedAreaData>(lot).m_BorderLanePrefab!=prefab) continue;
                var curve=em.GetComponentData<Curve>(copy).m_Bezier;
                var nodes=em.GetBuffer<Game.Areas.Node>(area,true);
                if(nodes.Length<3) continue;
                bool OnBorder(float2 p)
                {
                    for(int i=0;i<nodes.Length;i++)
                    {
                        var a=nodes[i].m_Position.xz;
                        var v=nodes[(i+1)%nodes.Length].m_Position.xz-a;
                        var q=a+v*math.saturate(math.dot(p-a,v)/math.max(.0001f,math.lengthsq(v)));
                        if(math.distancesq(q,p)<.04f) return true;
                    }
                    return false;
                }
                bool moved=!OnBorder(curve.a.xz)||!OnBorder(curve.d.xz)||!OnBorder(MathUtils.Position(curve,.5f).xz);
                bool replaced=false;
                foreach(var link in em.GetBuffer<SubLane>(area,true))
                {
                    var n=link.m_SubLane;
                    if(n==copy || !em.HasComponent<SecondaryLane>(n) || em.HasComponent<LandfillResetBorder>(n) ||
                        em.HasComponent<Deleted>(n) || em.HasComponent<Temp>(n) || em.HasComponent<Overridden>(n) ||
                        em.HasComponent<ConnectionLane>(n) || !em.HasComponent<UtilityLane>(n) ||
                        !em.HasComponent<Owner>(n) || em.GetComponentData<Owner>(n).m_Owner!=area ||
                        !em.HasComponent<PrefabRef>(n) || em.GetComponentData<PrefabRef>(n).m_Prefab!=prefab ||
                        !em.HasComponent<Curve>(n) || (em.HasBuffer<CutRange>(n) && em.GetBuffer<CutRange>(n,true).Length>0)) continue;
                    var native=em.GetComponentData<Curve>(n).m_Bezier;
                    if(LandfillCornerFenceHold.SameFootprint(curve,native) ||
                        (moved && OnBorder(native.a.xz) && OnBorder(native.d.xz))) { replaced=true; break; }
                }
                if(!replaced) continue;
                em.AddComponent<Deleted>(copy);
                Mod.log.Info($"RESET_BORDER_RETIRED area={area} temporary={copy} outlineChanged={moved}");
            }
        }

        private bool OffCurrentOutline(Entity extra, Entity host) => IsOldBorderTwin(EntityManager,extra,host);

        internal static bool IsOldBorderTwin(EntityManager em, Entity extra, Entity host)
        {
            if(!em.HasComponent<LandfillFenceTwin>(extra) || em.GetComponentData<LandfillFenceTwin>(extra).Area!=host ||
                !em.HasComponent<Storage>(host) || em.HasComponent<Deleted>(host) || em.HasComponent<Temp>(host) ||
                !em.HasBuffer<Game.Areas.Node>(host) || !em.HasComponent<PrefabRef>(host) ||
                !em.HasComponent<Owner>(extra) || em.GetComponentData<Owner>(extra).m_Owner!=host ||
                !em.HasComponent<Curve>(extra) || !em.HasComponent<PrefabRef>(extra) || !em.HasComponent<UtilityLane>(extra) ||
                em.HasComponent<Deleted>(extra) || em.HasComponent<Temp>(extra) || em.HasComponent<SecondaryLane>(extra) ||
                em.HasComponent<ConnectionLane>(extra) || em.HasComponent<Game.Objects.Attached>(extra) ||
                em.HasComponent<LandfillWorkClip>(extra)) return false;
            var lot=em.GetComponentData<PrefabRef>(host).m_Prefab;
            if(!em.HasComponent<EnclosedAreaData>(lot) ||
                em.GetComponentData<EnclosedAreaData>(lot).m_BorderLanePrefab!=em.GetComponentData<PrefabRef>(extra).m_Prefab) return false;
            if(em.HasBuffer<LandfillCornerFenceHold>(host))
                foreach(var route in em.GetBuffer<LandfillCornerFenceHold>(host,true))
                    foreach(var piece in route.Replacements) if(piece==extra) return false;
            var nodes=em.GetBuffer<Game.Areas.Node>(host,true);
            if(nodes.Length<3) return false;
            var curve=em.GetComponentData<Curve>(extra).m_Bezier;
            for(int j=0;j<=8;j++)
            {
                var p=MathUtils.Position(curve,j/8f).xz;
                float nearest=float.MaxValue;
                for(int i=0;i<nodes.Length;i++)
                {
                    var a=nodes[i].m_Position.xz;
                    var v=nodes[(i+1)%nodes.Length].m_Position.xz-a;
                    nearest=math.min(nearest,math.distancesq(p,a+v*math.saturate(math.dot(p-a,v)/math.max(.0001f,math.lengthsq(v)))));
                }
                if(nearest>.04f) return true;
            }
            return false;
        }

        private double m_NextStockCheck;
        protected override void OnUpdate()
        {
            if(m_Masked.Count==0 && m_Areas.IsEmptyIgnoreFilter && m_History.IsEmptyIgnoreFilter && m_Twins.IsEmptyIgnoreFilter) { m_LastHeldCount=-1; return; }
            // A modified existing lane does not necessarily get Created again.
            // Scan only held storage areas and their own lanes, never the entire network.
            if (m_CheckSavedLanes || UnityEngine.Time.realtimeSinceStartupAsDouble >= m_NextStockCheck)
            {
                m_NextStockCheck = UnityEngine.Time.realtimeSinceStartupAsDouble + 1;
                if(m_CheckSavedLanes)
                {
                    using var saved=m_Twins.ToEntityArray(Allocator.Temp);
                    foreach(var lane in saved)
                    {
                        var tag=EntityManager.GetComponentData<LandfillFenceTwin>(lane);
                        if(OffCurrentOutline(lane,tag.Area)) m_Masked.Add((lane,Entity.Null,tag.Area,tag.HadCuts));
                    }
                }
                m_CheckSavedLanes = false;
                // Reset removes the route record, but native borders can regenerate
                // afterwards. Keep checking matching pairs only on recorded sites.
                m_ResetAreas.Clear();
                using var history = m_History.ToEntityArray(Allocator.Temp);
                foreach (var site in history)
                {
                    var a = EntityManager.GetComponentData<LandfillPreparationProject>(site).Area;
                    if (EntityManager.HasComponent<Storage>(a) && EntityManager.HasBuffer<SubLane>(a) &&
                        !EntityManager.HasComponent<Deleted>(a) && !EntityManager.HasBuffer<LandfillCornerFenceHold>(a))
                        m_ResetAreas.Add(a);
                }
                RetireResetBorders();
                for(int index=m_Masked.Count-1;index>=0;index--)
                {
                    var (extra,native,host,hadCuts)=m_Masked[index];
                    if(OffCurrentOutline(extra,host))
                    {
                        // Retire only the tagged duplicate, never its native peer. Wait
                        // for the new perimeter to settle before deleting the old copy.
                        bool first=m_OffOutline.Add(extra);
                        if(!first && !EntityManager.HasComponent<Updated>(host) &&
                            !EntityManager.HasComponent<Updated>(extra) && IsFullFenceMask(extra) &&
                            EntityManager.HasBuffer<SubLane>(host) && !EntityManager.HasBuffer<LandfillCornerFenceHold>(host))
                        {
                            bool replacement=false;
                            foreach(var link in EntityManager.GetBuffer<SubLane>(host,true)){
                                var n=link.m_SubLane;
                                if(n!=extra && EntityManager.HasComponent<SecondaryLane>(n) &&
                                   !EntityManager.HasComponent<Deleted>(n) && !EntityManager.HasComponent<Temp>(n) &&
                                   EntityManager.HasComponent<Owner>(n) && EntityManager.GetComponentData<Owner>(n).m_Owner==host &&
                                   EntityManager.HasComponent<PrefabRef>(n) && EntityManager.GetComponentData<PrefabRef>(n).m_Prefab==
                                       EntityManager.GetComponentData<PrefabRef>(extra).m_Prefab){replacement=true;break;}
                            }
                            if(replacement){
                                EntityManager.AddComponent<Deleted>(extra);
                                m_OffOutline.Remove(extra);
                                m_Masked.RemoveAt(index);
                                Mod.log.Info($"RESIZE_DUPLICATE_RETIRED area={host} obsolete={extra}");
                                continue;
                            }
                        }
                        RefreshFenceMask(extra,first);
                        if(first) Mod.log.Info($"RESIZE_FENCE_TWIN area={host} old={extra} peer={native} fullMask={IsFullFenceMask(extra)}");
                        continue;
                    }
                    m_OffOutline.Remove(extra);
                    if(EntityManager.HasComponent<LandfillWorkClip>(native) && !EntityManager.HasComponent<Deleted>(native))continue;
                    if((EntityManager.HasBuffer<LandfillCornerFenceHold>(host) || m_ResetAreas.Contains(host)) &&
                        EntityManager.HasComponent<Curve>(extra) && EntityManager.HasComponent<Curve>(native) &&
                        !EntityManager.HasComponent<Deleted>(extra) &&
                        EntityManager.HasComponent<Owner>(extra) && EntityManager.HasComponent<Owner>(native) &&
                        EntityManager.GetComponentData<Owner>(extra).m_Owner==host &&
                        EntityManager.GetComponentData<Owner>(native).m_Owner==host &&
                        EntityManager.HasComponent<PrefabRef>(extra) && EntityManager.HasComponent<PrefabRef>(native) &&
                        EntityManager.GetComponentData<PrefabRef>(extra).m_Prefab==EntityManager.GetComponentData<PrefabRef>(native).m_Prefab &&
                        // Selection temporarily hides/overrides the permanent
                        // border. It doesn't change which copy owns the line.
                        !EntityManager.HasComponent<Deleted>(native) &&
                        !(EntityManager.HasBuffer<CutRange>(native) && EntityManager.GetBuffer<CutRange>(native,true).Length>0) &&
                        LandfillCornerFenceHold.SameFootprint(EntityManager.GetComponentData<Curve>(extra).m_Bezier,
                            EntityManager.GetComponentData<Curve>(native).m_Bezier))
                    {
                        RefreshFenceMask(extra,false);
                        continue;
                    }
                    if(EntityManager.HasBuffer<CutRange>(extra) && !EntityManager.HasComponent<Deleted>(extra))
                    {
                        var cuts=EntityManager.GetBuffer<CutRange>(extra);
                        if(cuts.Length==1 && cuts[0].m_CurveDelta.min==0f && cuts[0].m_CurveDelta.max==1f)
                        {
                            if(hadCuts) cuts.Clear();
                            else EntityManager.RemoveComponent<CutRange>(extra);
                            EntityManager.AddComponent<BatchesUpdated>(extra);
                        }
                    }
                    if(EntityManager.HasComponent<Hidden>(extra) && !EntityManager.HasComponent<Deleted>(extra))
                    {
                        EntityManager.RemoveComponent<Hidden>(extra);
                        EntityManager.AddComponent<BatchesUpdated>(extra);
                    }
                    if(EntityManager.HasComponent<LandfillFenceTwin>(extra)) EntityManager.RemoveComponent<LandfillFenceTwin>(extra);
                    m_Masked.RemoveAt(index);
                    m_LastHeldCount=-1;
                }
                using var areas = m_Areas.ToEntityArray(Allocator.Temp);
                using var candidates = new NativeList<Entity>(Allocator.Temp);
                foreach (Entity area in areas)
                    foreach (var lane in EntityManager.GetBuffer<SubLane>(area, true))
                        candidates.Add(lane.m_SubLane);
                foreach (Entity a in m_ResetAreas)
                    foreach (var reference in EntityManager.GetBuffer<SubLane>(a, true))
                        candidates.Add(reference.m_SubLane);
                foreach (Entity lane in candidates) HoldStockLane(lane,unlisted:true);
                // Recreated borders can have Owner but no SubLane reference.
                // Resolve these once on load/commit, outside the recurring scan.
                int scanKey = areas.Length * 397 + m_ResetAreas.Count;
                if(m_LastHeldCount!=scanKey)
                {
                    m_LastHeldCount=scanKey;
                    using var others=m_Unlisted.ToEntityArray(Allocator.Temp);
                    int checkedCount=0;
                    foreach(var lane in others)
                    {
                        var owner=EntityManager.GetComponentData<Owner>(lane).m_Owner;
                        if(!EntityManager.HasBuffer<LandfillCornerFenceHold>(owner) && !m_ResetAreas.Contains(owner)) continue;
                        checkedCount++;
                        HoldStockLane(lane,unlisted:true);
                    }
                    Mod.log.Info($"FENCE_OWNER_CHECK areas={areas.Length} owned={checkedCount}");
                }
            }
            using var created = m_NewLanes.ToEntityArray(Allocator.Temp);
            foreach (Entity lane in created) HoldStockLane(lane);
            using var previews = m_SelectionLanes.ToEntityArray(Allocator.Temp);
            foreach (Entity lane in previews) {
                if(m_PreviewTraces<18){
                    var host=EntityManager.GetComponentData<Owner>(lane).m_Owner;
                    if(EntityManager.HasComponent<Temp>(host) &&
                        EntityManager.HasBuffer<LandfillCornerFenceHold>(EntityManager.GetComponentData<Temp>(host).m_Original)){
                        var temp=EntityManager.GetComponentData<Temp>(lane);
                        var line=EntityManager.GetComponentData<Curve>(lane).m_Bezier;
                        Mod.log.Info($"RAIL_PREVIEW lane={lane} from={temp.m_Original} flags={temp.m_Flags} areaFlags={EntityManager.GetComponentData<Temp>(host).m_Flags} length={math.distance(line.a.xz,line.d.xz):F2} overridden={EntityManager.HasComponent<Overridden>(lane)}");
                        m_PreviewTraces++;
                    }
                }
                HoldStockLane(lane, selection: true);
            }
            if(previews.Length>0) ShowSafetyRails(previews);
        }
        private EntityQuery m_LiveRailViews;
        private void ShowSafetyRails(NativeArray<Entity> previews)
        {
            var hosts=new System.Collections.Generic.Dictionary<Entity,Entity>();
            foreach(var lane in previews){
                if(EntityManager.GetComponentData<Temp>(lane).m_Flags!=TempFlags.Select)continue;
                var owner=EntityManager.GetComponentData<Owner>(lane).m_Owner;
                if(!EntityManager.HasComponent<Temp>(owner)||EntityManager.HasComponent<Deleted>(owner))continue;
                var temp=EntityManager.GetComponentData<Temp>(owner);
                if(temp.m_Flags==TempFlags.Select && EntityManager.HasBuffer<ParkGuardPanel>(temp.m_Original))
                    hosts[owner]=temp.m_Original;
            }
            if(hosts.Count==0)return;
            using var live=m_LiveRailViews.ToEntityArray(Allocator.Temp);
            foreach(var item in hosts){
                var visible=new System.Collections.Generic.HashSet<Entity>();
                foreach(var lane in live)
                    if(EntityManager.GetComponentData<Owner>(lane).m_Owner==item.Key)
                        visible.Add(EntityManager.GetComponentData<Temp>(lane).m_Original);
                var guards=EntityManager.GetBuffer<ParkGuardPanel>(item.Value,true).AsNativeArray().ToArray();
                int added=0;
                foreach(var guard in guards){
                    var part=guard.Lane;
                    if(!visible.Add(part)||!EntityManager.HasComponent<LandfillRailStyle>(part)||
                       EntityManager.HasComponent<Deleted>(part)||!EntityManager.HasComponent<Owner>(part)||
                       EntityManager.GetComponentData<Owner>(part).m_Owner!=item.Value||
                       !EntityManager.HasComponent<AreaLane>(part)||!EntityManager.HasComponent<UtilityLane>(part)||
                       !EntityManager.HasComponent<Lane>(part)||!EntityManager.HasComponent<Curve>(part)||
                       !EntityManager.HasComponent<PrefabRef>(part)||
                       !EntityManager.HasComponent<NetLaneArchetypeData>(EntityManager.GetComponentData<PrefabRef>(part).m_Prefab))continue;
                    CopySelectedRail(item.Key,part);
                    added++;
                }
                if(added>0)Mod.log.Info($"PARK_GUARD_HOVER owner={item.Key} copied={added}");
            }
        }
        private int m_PreviewTraces;

        private bool IsFullFenceMask(Entity lane)
        {
            if(!EntityManager.HasBuffer<CutRange>(lane)) return false;
            var cuts=EntityManager.GetBuffer<CutRange>(lane,true);
            return cuts.Length==1 && cuts[0].m_CurveDelta.min==0f && cuts[0].m_CurveDelta.max==1f;
        }

        // Called only after checking both owners, actual prefab, full curve,
        // permanent secondary border and exclusions for openings and replacements.
        private void RepairExistingFencePair(Entity area, Entity extra, Entity native)
        {
            if(EntityManager.HasComponent<LandfillWorkClip>(extra)) return;
            foreach(var entry in m_Masked) if(entry.extra==extra) return;
            bool hadCuts=EntityManager.HasBuffer<CutRange>(extra);
            bool existing=IsFullFenceMask(extra);
            if(!existing && hadCuts && EntityManager.GetBuffer<CutRange>(extra,true).Length!=0) return;
            if(!EntityManager.HasComponent<LandfillFenceTwin>(extra))
                EntityManager.AddComponentData(extra,new LandfillFenceTwin { Area=area, HadCuts=hadCuts });
            else hadCuts=EntityManager.GetComponentData<LandfillFenceTwin>(extra).HadCuts;
            m_Masked.Add((extra,native,area,hadCuts));
            RefreshFenceMask(extra,true);
            Mod.log.Info($"FENCE_PAIR_REPAIR area={area} kept={native} masked={extra} recovered={existing}");
        }

        private void RefreshFenceMask(Entity extra,bool force)
        {
            bool missing=!EntityManager.HasBuffer<CutRange>(extra) || EntityManager.GetBuffer<CutRange>(extra,true).Length==0;
            if(!missing && !IsFullFenceMask(extra)) return;
            bool visible=!EntityManager.HasComponent<Hidden>(extra);
            // The render system consumes Hidden even while the native cut is
            // intact. Reapplying it each second dirties a working mesh.
            if(!force && !missing) return;
            if(missing)
            {
                var cuts=EntityManager.HasBuffer<CutRange>(extra)
                    ? EntityManager.GetBuffer<CutRange>(extra) : EntityManager.AddBuffer<CutRange>(extra);
                cuts.Add(new CutRange {m_CurveDelta=new Bounds1(0f,1f)});
            }
            if(visible) EntityManager.AddComponent<Hidden>(extra);
            EntityManager.AddComponent<BatchesUpdated>(extra);
            if(!force) Mod.log.Info($"FENCE_MASK_RESTORED extra={extra} cutLost={missing} visible={visible}");
        }

        private void HoldStockLane(Entity lane, bool selection = false, bool unlisted = false)
        {
            if (!EntityManager.Exists(lane) || EntityManager.HasComponent<Deleted>(lane) ||
                EntityManager.HasComponent<Temp>(lane) != selection || EntityManager.HasComponent<Overridden>(lane) ||
                (!unlisted && !EntityManager.HasComponent<AreaLane>(lane)) ||
                !EntityManager.HasComponent<UtilityLane>(lane) || EntityManager.HasComponent<ConnectionLane>(lane) ||
                !EntityManager.HasComponent<Owner>(lane) || !EntityManager.HasComponent<Curve>(lane) ||
                !EntityManager.HasComponent<PrefabRef>(lane) ||
                EntityManager.HasBuffer<CutRange>(lane) && EntityManager.GetBuffer<CutRange>(lane, true).Length > 0 &&
                !(unlisted && IsFullFenceMask(lane)))
                return;
            Entity owner = EntityManager.GetComponentData<Owner>(lane).m_Owner;
            Entity area = owner;
            if (selection)
            {
                if (!EntityManager.HasComponent<Temp>(owner) || EntityManager.HasComponent<Deleted>(owner) ||
                    EntityManager.GetComponentData<Temp>(lane).m_Flags != TempFlags.Select) return;
                var preview = EntityManager.GetComponentData<Temp>(owner);
                if (preview.m_Flags != TempFlags.Select) return;
                area = preview.m_Original;
            }
            if (!EntityManager.Exists(area) || EntityManager.HasComponent<Deleted>(area) ||
                EntityManager.HasComponent<Temp>(area) || !EntityManager.HasComponent<Storage>(area) ||
                !EntityManager.HasComponent<PrefabRef>(area)) return;
            bool held = EntityManager.HasBuffer<LandfillCornerFenceHold>(area);
            if(selection)
            {
                var source=EntityManager.GetComponentData<Temp>(lane).m_Original;
                if(EntityManager.HasComponent<LandfillRailStyle>(source) &&
                   EntityManager.HasComponent<Owner>(source) && EntityManager.GetComponentData<Owner>(source).m_Owner==area &&
                   EntityManager.HasComponent<PrefabRef>(source) && EntityManager.HasComponent<Curve>(source) &&
                   !EntityManager.HasComponent<Deleted>(source) &&
                   LandfillCornerFenceHold.SameFootprint(EntityManager.GetComponentData<Curve>(source).m_Bezier,
                       EntityManager.GetComponentData<Curve>(lane).m_Bezier))
                {
                    var rail=EntityManager.GetComponentData<LandfillRailStyle>(source);
                    if(EntityManager.GetComponentData<PrefabRef>(source).m_Prefab==rail.Style &&
                       EntityManager.GetComponentData<PrefabRef>(lane).m_Prefab==rail.Original)
                    {
                        EntityManager.SetComponentData(lane,new PrefabRef(rail.Style));
                        EntityManager.AddComponent<Updated>(lane);
                        EntityManager.AddComponent<BatchesUpdated>(lane);
                    }
                    return;
                }
            }
            if (!held && (selection || !unlisted || !m_ResetAreas.Contains(area))) return;
            Entity prefab = EntityManager.GetComponentData<PrefabRef>(lane).m_Prefab;
            Entity areaPrefab = EntityManager.GetComponentData<PrefabRef>(area).m_Prefab;
            if (!EntityManager.HasComponent<EnclosedAreaData>(areaPrefab) ||
                (!selection && EntityManager.GetComponentData<EnclosedAreaData>(areaPrefab).m_BorderLanePrefab != prefab) ||
                !EntityManager.HasComponent<UtilityLaneData>(prefab) ||
                EntityManager.GetComponentData<UtilityLaneData>(prefab).m_UtilityTypes != UtilityTypes.Fence) return;
            Bezier4x3 curve = EntityManager.GetComponentData<Curve>(lane).m_Bezier;
            // Some persistent twins are ordinary SubLanes. Never retire a recorded
            // replacement, even when an unchanged flank follows the original line.
            if (!selection && held)
                foreach (var route in EntityManager.GetBuffer<LandfillCornerFenceHold>(area, true))
                    foreach (var replacement in route.Replacements)
                        if (replacement == lane) return;
            // Unchanged sides can carry two coincident versions of the same
            // border after a native rebuild. Keep the game's secondary border.
            // Never merge by bounds, or across an entrance, owner or grade.
            if (!selection && !EntityManager.HasComponent<SecondaryLane>(lane) &&
                !EntityManager.HasComponent<Game.Objects.Attached>(lane) &&
                EntityManager.HasBuffer<SubLane>(area))
            {
                Entity keep = Entity.Null;
                foreach (var sub in EntityManager.GetBuffer<SubLane>(area,true))
                {
                    var candidate = sub.m_SubLane;
                    if (!EntityManager.HasComponent<SecondaryLane>(candidate) ||
                        !EntityManager.HasComponent<AreaLane>(candidate) ||
                        !EntityManager.HasComponent<UtilityLane>(candidate) ||
                        EntityManager.HasComponent<ConnectionLane>(candidate) ||
                        EntityManager.HasComponent<Deleted>(candidate) || EntityManager.HasComponent<Temp>(candidate) ||
                        EntityManager.HasComponent<Overridden>(candidate) ||
                        EntityManager.HasComponent<Game.Objects.Attached>(candidate) ||
                        !EntityManager.HasComponent<Owner>(candidate) ||
                        EntityManager.GetComponentData<Owner>(candidate).m_Owner != area ||
                        !EntityManager.HasComponent<PrefabRef>(candidate) ||
                        EntityManager.GetComponentData<PrefabRef>(candidate).m_Prefab != prefab ||
                        !EntityManager.HasComponent<Curve>(candidate) ||
                        EntityManager.HasBuffer<CutRange>(candidate) && EntityManager.GetBuffer<CutRange>(candidate,true).Length>0)
                        continue;
                    var other=EntityManager.GetComponentData<Curve>(candidate).m_Bezier;
                    if(!LandfillCornerFenceHold.SameFootprint(curve,other)) continue;
                    bool forward=math.distancesq(curve.a.xz,other.a.xz)<.0004f;
                    var heights=new float4(curve.a.y,curve.b.y,curve.c.y,curve.d.y);
                    var peer=new float4(other.a.y,other.b.y,other.c.y,other.d.y);
                    float difference=math.cmax(math.abs(heights-(forward?peer:peer.wzyx)));
                    // Recheck listed links too, in case selection hid the peer on load.
                    if(EntityManager.HasComponent<Hidden>(candidate)) continue;
                    if(EntityManager.HasComponent<Hidden>(lane) && !unlisted) continue;
                    // Both native and restored borders can be in SubLane. Their
                    // stored elevations differ on terrain-conforming meshes.
                    // Only mask these during the full owner-validated pass.
                    if(difference>.05f && !unlisted) continue;
                    keep=candidate;
                    break;
                }
                if(keep!=Entity.Null)
                {
                    if (held)
                    foreach(var route in EntityManager.GetBuffer<LandfillCornerFenceHold>(area,true))
                    {
                        if(LandfillCornerFenceHold.SameFootprint(curve,route.Incoming) ||
                           LandfillCornerFenceHold.SameFootprint(curve,route.Outgoing)) { keep=Entity.Null; break; }
                        foreach(var piece in route.Replacements) if(piece==keep) return;
                    }
                    if(keep!=Entity.Null)
                    {
                        RepairExistingFencePair(area,lane,keep);
                        return;
                    }
                }
            }
            if(!held || (unlisted && !EntityManager.HasComponent<AreaLane>(lane))) return;
            foreach (var hold in EntityManager.GetBuffer<LandfillCornerFenceHold>(area, true))
            {
                if ((!LandfillCornerFenceHold.SameFootprint(curve, hold.Incoming) &&
                    !LandfillCornerFenceHold.SameFootprint(curve, hold.Outgoing)) ||
                    !HasReplacementRoute(area, EntityManager.GetComponentData<EnclosedAreaData>(areaPrefab).m_BorderLanePrefab, hold)) continue;
                if (selection)
                    ReplaceSelectionLane(lane, owner, prefab, curve, hold);
                else
                {
                    EntityManager.AddComponent<BatchesUpdated>(lane);
                    EntityManager.AddComponent<Deleted>(lane);
                    SuppressedCount++;
                    Mod.log.Info($"STOCK_FENCE_RETIRED area={area} lane={lane} count={SuppressedCount}");
                }
                return;
            }
        }

        private void ReplaceSelectionLane(Entity stock, Entity owner, Entity prefab, Bezier4x3 curve, LandfillCornerFenceHold hold)
        {
            Entity original = EntityManager.GetComponentData<Temp>(stock).m_Original;
            foreach (Entity replacement in hold.Replacements)
                if (replacement == original) return;
            if (!EntityManager.HasComponent<NetLaneArchetypeData>(prefab)) return;
            foreach(Entity part in hold.Replacements)
                if(!EntityManager.HasComponent<NetLaneArchetypeData>(EntityManager.GetComponentData<PrefabRef>(part).m_Prefab)) return;
            // Native selection can create one temporary stock lane for each side of a
            // join. One side owns the temporary replacement route so it appears once.
            bool renderRoute = LandfillCornerFenceHold.SameFootprint(curve, hold.Incoming);
            if (renderRoute)
            {
                foreach (Entity replacement in hold.Replacements)
                {
                    CopySelectedRail(owner,replacement);
                }
            }
            EntityManager.AddComponent<Deleted>(stock);
            Mod.log.Info($"LANDFILL_FENCE_SELECTION stock={stock} owner={owner} spans={(renderRoute ? hold.Replacements.Length : 0)}");
        }

        private void CopySelectedRail(Entity owner,Entity replacement)
        {
            var asset=EntityManager.GetComponentData<PrefabRef>(replacement).m_Prefab;
            Entity copy = EntityManager.CreateEntity(EntityManager.GetComponentData<NetLaneArchetypeData>(asset).m_AreaLaneArchetype);
            EntityManager.SetComponentData(copy, EntityManager.GetComponentData<PrefabRef>(replacement));
            EntityManager.AddComponentData(copy, new Owner(owner));
            EntityManager.AddComponentData(copy, new Temp(replacement, TempFlags.Select));
            EntityManager.SetComponentData(copy, EntityManager.GetComponentData<AreaLane>(replacement));
            EntityManager.SetComponentData(copy, EntityManager.GetComponentData<UtilityLane>(replacement));
            EntityManager.SetComponentData(copy, EntityManager.GetComponentData<Curve>(replacement));
            if(EntityManager.HasBuffer<Game.Rendering.CustomMeshColor>(replacement) &&
               EntityManager.IsComponentEnabled<Game.Rendering.CustomMeshColor>(replacement))
            {
                var colors=EntityManager.HasBuffer<Game.Rendering.CustomMeshColor>(copy)
                    ?EntityManager.GetBuffer<Game.Rendering.CustomMeshColor>(copy)
                    :EntityManager.AddBuffer<Game.Rendering.CustomMeshColor>(copy);
                colors.CopyFrom(EntityManager.GetBuffer<Game.Rendering.CustomMeshColor>(replacement,true));
                EntityManager.SetComponentEnabled<Game.Rendering.CustomMeshColor>(copy,true);
            }
            var path = EntityManager.GetComponentData<Lane>(replacement);
            path.m_StartNode = new PathNode(owner, path.m_StartNode.GetLaneIndex());
            path.m_MiddleNode = new PathNode(owner, path.m_MiddleNode.GetLaneIndex());
            path.m_EndNode = new PathNode(owner, path.m_EndNode.GetLaneIndex());
            EntityManager.SetComponentData(copy, path);
            if (!EntityManager.HasComponent<Created>(copy)) EntityManager.AddComponent<Created>(copy);
            if (!EntityManager.HasComponent<Updated>(copy)) EntityManager.AddComponent<Updated>(copy);
        }

        private bool HasReplacementRoute(Entity area, Entity currentBorderPrefab, LandfillCornerFenceHold hold)
        {
            bool sameSpan = hold.Replacements.Length == 1 && LandfillCornerFenceHold.SameFootprint(hold.Incoming, hold.Outgoing);
            if (hold.Replacements.Length < 3 && !sameSpan) return false;
            foreach (Entity lane in hold.Replacements)
                if (!EntityManager.Exists(lane) || EntityManager.HasComponent<Deleted>(lane) ||
                    EntityManager.HasComponent<Temp>(lane) || EntityManager.HasComponent<SecondaryLane>(lane) ||
                    !EntityManager.HasComponent<AreaLane>(lane) || !EntityManager.HasComponent<Curve>(lane) ||
                    !EntityManager.HasComponent<Lane>(lane) || !EntityManager.HasComponent<UtilityLane>(lane) ||
                    !EntityManager.HasComponent<Owner>(lane) || EntityManager.GetComponentData<Owner>(lane).m_Owner != area ||
                    !EntityManager.HasComponent<PrefabRef>(lane) ||
                    (EntityManager.GetComponentData<PrefabRef>(lane).m_Prefab != currentBorderPrefab &&
                     (!EntityManager.HasComponent<LandfillRailStyle>(lane) ||
                      EntityManager.GetComponentData<LandfillRailStyle>(lane).Original!=currentBorderPrefab ||
                      EntityManager.GetComponentData<LandfillRailStyle>(lane).Style!=EntityManager.GetComponentData<PrefabRef>(lane).m_Prefab)) ||
                    sameSpan && !LandfillCornerFenceHold.SameFootprint(EntityManager.GetComponentData<Curve>(lane).m_Bezier,
                        hold.Incoming)) return false;
            return true;
        }
    }
}
