using System;
using System.Collections.Generic;
using Colossal.Serialization.Entities;
using Game.Areas;
using Game.Common;
using Game.Prefabs;
using Game.Rendering;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    public struct LandfillExteriorCover : IComponentData, ISerializable
    {
        internal Entity Facility;
        internal int Index;
        internal bool Corner, Dirt;

        public void Serialize<T>(T writer) where T : IWriter
        {
            writer.Write(Facility);
            writer.Write(Index);
            writer.Write(Corner);
            writer.Write(Dirt);
        }

        public void Deserialize<T>(T reader) where T : IReader
        {
            reader.Read(out Facility);
            reader.Read(out Index);
            reader.Read(out Corner);
            reader.Read(out Dirt);
        }
    }

    public partial class LandfillSurfacePrototype
    {
        internal void RegisterExteriorCover(Entity surface, Entity facility, int index, bool corner, bool dirt)
        {
            EM.AddComponentData(surface, new LandfillExteriorCover { Facility = facility, Index = index, Corner = corner, Dirt = dirt });
        }

#if LANDFILL_PREPARATION_TRIAL
        private void ImportRecordedExteriorCovers(Entity facility, LandfillPreparationDraft draft, float2[] outline)
        {
            using var query = EM.CreateEntityQuery(ComponentType.ReadOnly<LandfillTimedSurface>(),
                ComponentType.ReadOnly<PrefabRef>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            using var surfaces = query.ToEntityArray(Allocator.Temp);
            using var corners = EM.HasBuffer<LandfillCornerFinish>(facility) ?
                EM.GetBuffer<LandfillCornerFinish>(facility, true).ToNativeArray(Allocator.Temp) : new NativeArray<LandfillCornerFinish>(0, Allocator.Temp);
            using var sections = EM.HasBuffer<LandfillTimedSection>(facility) ?
                EM.GetBuffer<LandfillTimedSection>(facility, true).ToNativeArray(Allocator.Temp) : new NativeArray<LandfillTimedSection>(0, Allocator.Temp);
            foreach (Entity surface in surfaces)
            {
                var previous = EM.GetComponentData<LandfillTimedSurface>(surface);
                if (previous.Facility != facility || EM.HasComponent<LandfillExteriorCover>(surface)) continue;
                foreach (var corner in corners)
                {
                    if (corner.Node != previous.Section ||
                        !LandfillCornerFinish.TryExteriorMaterial(draft, outline, corner.Node, out bool dirt) ||
                        dirt != corner.Dirt || !MatchesExteriorCorner(surface, corner)) continue;
                    RegisterExteriorCover(surface, facility, corner.Node, corner: true, dirt: corner.Dirt);
                    break;
                }
                if (EM.HasComponent<LandfillExteriorCover>(surface) || (uint)previous.Section >= sections.Length) continue;
                var section = sections[previous.Section];
                if (section.Edge < 0 || section.Edge >= outline.Length || draft.Choices.Length != outline.Length * 3) continue;
                int treatment = draft.Choices[section.Edge * 3];
                if (treatment != 2 && treatment != 4) continue;
                var shoulder = new List<float3>();
                foreach (float2 point in LandfillPreparationTrial.TimedSurfaceRing(section))
                    shoulder.Add(new float3(point.x, 0, point.y));
                if (Matches(surface, shoulder)) RegisterExteriorCover(surface, facility, section.Edge, corner: false, dirt: treatment == 2);
            }
        }
#endif

        private bool MatchesExteriorCorner(Entity surface, LandfillCornerFinish corner)
        {
            var ring = new List<float3>(corner.Surface.Length);
            foreach (float2 point in corner.Surface) ring.Add(new float3(point.x, 0, point.y));
            return ring.Count >= 3 && Matches(surface, ring);
        }

        private bool ApprovedExteriorCover(Entity surface, LandfillExteriorCover record, LandfillPreparationDraft draft, float2[] outline)
        {
            if (record.Index < 0 || record.Index >= outline.Length || outline.Length * 3 != draft.Choices.Length) return false;
            if (!record.Corner)
            {
                int treatment = draft.Choices[record.Index * 3];
                return treatment == (record.Dirt ? 2 : 4);
            }
            if (!LandfillCornerFinish.TryExteriorMaterial(draft, outline, record.Index, out bool dirt) || dirt != record.Dirt ||
                !EM.HasBuffer<LandfillCornerFinish>(record.Facility)) return false;
            foreach (var corner in EM.GetBuffer<LandfillCornerFinish>(record.Facility, true))
                if (corner.Node == record.Index && corner.Dirt == dirt && MatchesExteriorCorner(surface, corner)) return true;
            return false;
        }

        private void RefreshLoadedExteriorCovers(Dictionary<Entity, Entity> activeLayers)
        {
            using var query = EM.CreateEntityQuery(ComponentType.ReadOnly<LandfillExteriorCover>(),
                ComponentType.ReadOnly<Surface>(), ComponentType.ReadOnly<PrefabRef>(),
                ComponentType.ReadOnly<SurfaceLayerData>(), ComponentType.ReadOnly<Game.Areas.Area>(),
                ComponentType.ReadOnly<Node>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>(),
                ComponentType.Exclude<Hidden>(), ComponentType.Exclude<Owner>(), ComponentType.Exclude<Storage>());
            using var surfaces = query.ToEntityArray(Allocator.Temp);
            foreach (Entity surface in surfaces)
            {
                var record = EM.GetComponentData<LandfillExteriorCover>(surface);
                if (!activeLayers.TryGetValue(record.Facility, out Entity layer) ||
                    EM.GetComponentData<PrefabRef>(surface).m_Prefab != layer) continue;
                if (!EM.HasComponent<Updated>(surface)) EM.AddComponent<Updated>(surface);
                Mod.log.Info($"GRADED_EXTERIOR_RELOAD_REFRESH facility={record.Facility} surface={surface} edge={record.Index + 1} corner={record.Corner}");
            }
        }

        // Older dirt shoulders reached two metres into the waste. Tighten only
        // their internal lap, leaving the saved outside perimeter and cap untouched.
        private void TrimRestoredDirt(Entity surface, LandfillExteriorCover record, float2[] outline)
        {
            if(record.Corner || !record.Dirt || outline.Length<3) return;
            var ring=EM.GetBuffer<Node>(surface);
            int changed=0;
            for(int i=0;i<ring.Length;i++)
            {
                var vertex=ring[i];
                float2 p=vertex.m_Position.xz;
                if(!LandfillOutwardCornerGrade.InsideRing(outline,p)) continue;
                var start=outline[record.Index];
                var end=outline[(record.Index+1)%outline.Length];
                float2 v=end-start;
                float2 anchor=start+v*math.saturate(math.dot(p-start,v)/math.max(.001f,math.lengthsq(v)));
                // At a shared corner the two polygons must keep the same vertex.
                if(math.abs(math.distance(p,start)-2f)<.015f) anchor=start;
                else if(math.abs(math.distance(p,end)-2f)<.015f) anchor=end;
                float lap=math.distance(p,anchor);
                if(lap<=LandfillOutwardCornerGrade.DirtLap+.01f || lap>2.02f) continue;
                var q=anchor+(p-anchor)*(LandfillOutwardCornerGrade.DirtLap/lap);
                if(!LandfillOutwardCornerGrade.InsideRing(outline,q)) continue;
                vertex.m_Position.xz=q;
                ring[i]=vertex;
                changed++;
            }
            if(changed>0) Mod.log.Info($"DIRT_LAP edge={record.Index+1} trimmed={changed} lap={LandfillOutwardCornerGrade.DirtLap}");
        }

        // Run only at a material transition. Diagnostic failure must not touch the cap.
        private void TraceCoverPiece(Entity site, Entity piece, string role)
        {
            try
            {
                var prefab = EM.GetComponentData<PrefabRef>(piece).m_Prefab;
                var render = EM.GetComponentData<RenderedAreaData>(prefab);
                var nodes = EM.GetBuffer<Node>(piece, true);
                float low = float.PositiveInfinity, high = float.NegativeInfinity;
                foreach (var node in nodes)
                {
                    low = math.min(low, node.m_Position.y);
                    high = math.max(high, node.m_Position.y);
                }
                var layer = EM.HasComponent<SurfaceLayerData>(piece) ?
                    EM.GetComponentData<SurfaceLayerData>(piece).m_Layer.ToString() : "none";
                var batch = EM.HasComponent<Game.Areas.Batch>(piece) ?
                    EM.GetComponentData<Game.Areas.Batch>(piece).m_BatchIndex.ToString() : "pending";
                Mod.log.Info($"CAP_RENDER site={site} role={role} piece={piece} prefab={prefab} name={m_Prefabs.GetPrefab<SurfacePrefab>(prefab).name} layer={layer} flags={EM.GetComponentData<Game.Areas.Area>(piece).m_Flags} nodes={nodes.Length} y={low:F2}..{high:F2} offset={render.m_HeightOffset} batches={render.m_BatchIndex}/{render.m_AboveBatchIndex}/{render.m_BelowBatchIndex} current={batch} hidden={EM.HasComponent<Hidden>(piece)} meshColor={EM.HasComponent<MeshColor>(piece)}");
            }
            catch (Exception e) { Mod.log.Warn($"CAP_RENDER unavailable for {piece}: {e.Message}"); }
        }

        private void UpdateExteriorCoverLayers(Entity facility, Entity layer, bool restore, bool refreshDirt = false)
        {
            if (!EM.HasComponent<LandfillPreparationDraft>(facility) || !EM.HasBuffer<LandfillPreparationOutline>(facility)) return;
            var outlineBuffer = EM.GetBuffer<LandfillPreparationOutline>(facility, true);
            var outline = new float2[outlineBuffer.Length];
            for (int i = 0; i < outline.Length; i++) outline[i] = outlineBuffer[i].Position.xz;
            var draft = EM.GetComponentData<LandfillPreparationDraft>(facility);
#if LANDFILL_PREPARATION_TRIAL
            if (!restore) ImportRecordedExteriorCovers(facility, draft, outline);
#endif
            using var query = EM.CreateEntityQuery(ComponentType.ReadOnly<LandfillExteriorCover>(), ComponentType.ReadOnly<PrefabRef>(),
                ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            using var surfaces = query.ToEntityArray(Allocator.Temp);
            var replacements = new List<(Entity Previous, Entity Next)>();
            try
            {
                foreach (Entity surface in surfaces)
                {
                    var record = EM.GetComponentData<LandfillExteriorCover>(surface);
                    if (record.Facility != facility || !ApprovedExteriorCover(surface, record, draft, outline)) continue;
                    TraceCoverPiece(facility, surface, $"old-{record.Index}-{record.Corner}");
                    Entity prefab = layer;
                    if (restore)
                    {
                        if (record.Dirt)
                        {
                            if (!TryResolveGradingDirt(out prefab)) continue;
                        }
                        else
                        {
                            if (!m_Prefabs.TryGetPrefab(new PrefabID(nameof(SurfacePrefab), "Landfill Surface 01"), out var waste)) continue;
                            prefab = m_Prefabs.GetEntity(waste);
                        }
                    }
                    // The temporary dirt shoulder was meshed before the grade changed.
                    // Refresh it once at Dirt commit, even though the material matches.
                    if (prefab == Entity.Null) continue;
                    if (EM.GetComponentData<PrefabRef>(surface).m_Prefab == prefab &&
                        !(refreshDirt && record.Dirt && !restore)) continue;
                    Require(EM.HasComponent<SurfaceData>(prefab) && EM.HasComponent<AreaData>(prefab) &&
                        EM.HasComponent<RenderedAreaData>(prefab), "The exterior cover layer has no renderable surface");
                    Require(EM.HasComponent<Surface>(surface) && EM.HasComponent<SurfaceLayerData>(surface) &&
                        EM.HasComponent<Game.Areas.Area>(surface) && EM.HasBuffer<Node>(surface) &&
                        !EM.HasComponent<Owner>(surface) && !EM.HasComponent<Storage>(surface),
                        "The exterior cover is no longer a standalone surface");

                    // The native area batch allocator owns the old material's mesh allocation.
                    // Create a fresh standalone native area and let Deleted retire the old batch.
                    Entity replacement = EM.CreateEntity(EM.GetComponentData<AreaData>(prefab).m_Archetype);
                    replacements.Add((surface, replacement));
                    EM.SetComponentData(replacement, new PrefabRef(prefab));
                    EM.SetComponentData(replacement, EM.GetComponentData<Game.Areas.Area>(surface));
                    EM.SetComponentData(replacement, EM.GetComponentData<SurfaceLayerData>(surface));
                    EM.GetBuffer<Node>(replacement).CopyFrom(EM.GetBuffer<Node>(surface, true).AsNativeArray());
                    if(restore) TrimRestoredDirt(replacement,record,outline);
                    EM.AddComponentData(replacement, record);
                    TraceCoverPiece(facility, replacement, $"new-{record.Index}-{record.Corner}");
                }
            }
            catch (Exception error)
            {
                foreach (var replacement in replacements) EM.AddComponent<Deleted>(replacement.Next);
                Mod.log.Warn($"Exterior cover update failed for {facility}: {error.Message}");
                return;
            }
            foreach (var replacement in replacements) EM.AddComponent<Deleted>(replacement.Previous);
            if (replacements.Count != 0)
                Mod.log.Info($"EXTERIOR_COVER_LAYER facility={facility} prefab={layer} restored={restore} surfaces={replacements.Count}");
        }
    }
}
