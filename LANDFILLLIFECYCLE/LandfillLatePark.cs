using System;
using System.Collections.Generic;
using System.Linq;
using Colossal.Serialization.Entities;
using Game.Common;
using Game.Prefabs;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    // A grade can commit just before a save. Keep its publication request until the surface is ready.
    public struct LateParkPending : IComponentData, ISerializable
    {
        internal int Revision,Edge,Ratio,Range;
        public void Serialize<T>(T w) where T:IWriter {w.Write(Revision);w.Write(Edge);w.Write(Ratio);w.Write(Range);}
        public void Deserialize<T>(T r) where T:IReader {r.Read(out Revision);r.Read(out Edge);r.Read(out Ratio);r.Read(out Range);}
    }

    public sealed partial class LandfillPreparationSystem
    {
        internal void PublishLatePark(Entity site)
        {
            var em=EntityManager;
            if(!em.HasComponent<LateParkPending>(site))return;
            var request=em.GetComponentData<LateParkPending>(site);
            var map=m_Surface.ReadParkHeightmap(site)??throw new InvalidOperationException("Missing cap levels for Parks.");
            var h=map.Header;
            if(h.Revision!=request.Revision||!em.HasComponent<LandfillPreparationDraft>(site))
                throw new InvalidOperationException("Parks revision changed.");
            var original=em.GetComponentData<LandfillPreparationDraft>(site);
            var draft=original;
            int slot=3*(request.Edge-1);
            if(slot<0||slot+2>=draft.Choices.Length||draft.Choices[slot]!=0&&draft.Choices[slot]!=2)
                throw new InvalidOperationException("The saved edge is locked.");
            draft.Choices[slot]=2;
            draft.Choices[slot+1]=4*request.Ratio+1;
            draft.Choices[slot+2]=request.Range;

            var park=new ParkSnapshot{Site=site,Header=h};
            var paths=em.GetBuffer<LandfillParkPath>(site,true);
            for(int i=h.Paths.x;i<h.Paths.x+h.Paths.y;i++){
                var path=paths[i];
                // Preserve the native polygon, construction history and access exclusions.
                if(path.Kind<=4)park.Paths.Add(path);
            }
            CaptureParkLanes(park);
            int access=park.Paths.Count(p=>p.Kind==8)/4;
            int oldAccess=0;
            for(int i=h.Paths.x;i<h.Paths.x+h.Paths.y;i++)if(paths[i].Kind==8)oldAccess++;
            if(access*4!=oldAccess)throw new InvalidOperationException("Access connections changed during grading.");
            // Kinds 10 and 11 are finished grass polygons and live panel curves. 12 is supplemental fencing.
            int covers=0,rails=0;
            void Surface(Entity c){
                if(em.HasComponent<Hidden>(c)||em.HasComponent<Deleted>(c))return;
                var nodes=em.GetBuffer<Game.Areas.Node>(c,true);
                if(nodes.Length<3)throw new InvalidOperationException("Invalid grass perimeter.");
                foreach(var p in nodes)park.Paths.Add(new LandfillParkPath{Kind=10,Piece=covers,Point=p.m_Position.xz});
                covers++;
            }
            Surface(m_Surface.LateMainCover(site));
            using(var additions=em.CreateEntityQuery(ComponentType.ReadOnly<LateShoulder>(),ComponentType.Exclude<Deleted>(),ComponentType.Exclude<Temp>()))
            using(var panels=additions.ToEntityArray(Allocator.Temp))
                foreach(var c in panels)if(em.GetComponentData<LateShoulder>(c).Facility==site)Surface(c);
            using(var query=em.CreateEntityQuery(ComponentType.ReadOnly<LandfillExteriorCover>(),ComponentType.Exclude<Deleted>()))
            using(var pieces=query.ToEntityArray(Allocator.Temp))
                foreach(var c in pieces)if(em.GetComponentData<LandfillExteriorCover>(c).Facility==site)Surface(c);
            var safety=new HashSet<Entity>();
            if(em.HasBuffer<ParkGuardPanel>(h.Area))foreach(var panel in em.GetBuffer<ParkGuardPanel>(h.Area,true))safety.Add(panel.Lane);
            foreach(var lane in m_Surface.LateRailIds(h.Area).OrderBy(l=>l.Index)){
                if(!em.Exists(lane)||em.HasComponent<Deleted>(lane)||em.HasComponent<Hidden>(lane)||em.HasComponent<Temp>(lane)||
                   !em.HasComponent<LandfillRailStyle>(lane)||!em.HasComponent<Game.Net.Curve>(lane)||
                   !em.HasComponent<Owner>(lane)||em.GetComponentData<Owner>(lane).m_Owner!=h.Area)continue;
                var b=em.GetComponentData<Game.Net.Curve>(lane).m_Bezier;
                foreach(var p in new[]{b.a,b.b,b.c,b.d})
                    park.Paths.Add(new LandfillParkPath{Kind=safety.Contains(lane)?12:11,Piece=rails,Point=p.xz});
                rails++;
            }
            if(covers==0||rails==0)throw new InvalidOperationException("The completed cap or fence is missing.");
            park.Samples.AddRange(map.Grades);
            MeasureFinishedParkSurface(park);
            float worst=0;
            var changed=new HashSet<int2>();
            foreach(var row in em.GetBuffer<LateBankCell>(site,true))if(row.Revision==h.Revision)changed.Add(row.Pixel);
            for(int i=0;i<park.Samples.Count;i++){
                var sample=park.Samples[i];
                if(changed.Contains(sample.Pixel))worst=math.max(worst,math.abs(sample.After-map.Levels[i].Cap)/h.Scale.y);
                else if(sample.After!=map.Levels[i].Cap){
                    // Preserve untouched recorded hills. An unrelated live edit must not silently become imported soil.
                    sample.After=map.Levels[i].Cap;park.Samples[i]=sample;
                }
            }
            // Carry the new perimeter into Parks and drop the retired fence-only
            // exclusion on filled cells. Never clear access or other restrictions.
            var perimeter=m_Surface.RailFootprint(h);
            int siteFence=1<<(int)PlatKind.SiteFence;
            for(int i=0;i<park.Samples.Count;i++){
                var sample=park.Samples[i];
                if(perimeter.Contains(sample.Pixel))sample.Restrictions|=siteFence;
                else if(changed.Contains(sample.Pixel)&&sample.Restrictions==siteFence)sample.Restrictions=0;
                park.Samples[i]=sample;
            }
            var levels=em.GetBuffer<ParkTerrainLevel>(site);
            var header=em.GetBuffer<LandfillParkRevision>(site);
            var samples=em.GetBuffer<LandfillParkSample>(site);
            int oldPaths=paths.Length,oldChoices=em.GetBuffer<LandfillParkChoice>(site,true).Length;
            try{
                em.SetComponentData(site,draft);
                park.Plan=ReadGradingDraft(site);
                if(!park.Plan.Contains(":")||park.Plan.EndsWith(":"))throw new InvalidOperationException("Cannot encode updated Parks plan.");
                h.Paths=AppendPark(site,park.Paths);
                h.Plan=AppendPark(site,park.Plan.Select(c=>new LandfillParkChoice{Value=checked((byte)c)}).ToList());
                for(int i=0;i<park.Samples.Count;i++){
                    var sample=park.Samples[i];samples[h.Samples.x+i]=sample;
                    var v=levels[i];v.Block=sample.Restrictions;v.Cap=v.Conversion=sample.After;levels[i]=v;
                }
                header[header.Length-1]=h;
            }catch{
                em.SetComponentData(site,original);
                em.GetBuffer<LandfillParkPath>(site).ResizeUninitialized(oldPaths);
                em.GetBuffer<LandfillParkChoice>(site).ResizeUninitialized(oldChoices);
                for(int i=0;i<map.Levels.Length;i++){levels[i]=map.Levels[i];samples[h.Samples.x+i]=map.Grades[i];}
                throw;
            }
            em.RemoveComponent<LateParkPending>(site);
            Mod.log.Info($"LATE_PARK edge={request.Edge} ratio={request.Ratio} samples={h.Samples.y} surfaceRings={covers} rails={rails} access={access} measuredDelta={worst:F4} area={h.FinishedArea:F1}");
        }
    }
}