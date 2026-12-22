using System;
using System.Collections.Generic;
using System.Linq;
using Game.Areas;
using Game.Common;
using Game.Simulation;
using Unity.Entities;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    public sealed partial class LandfillPreparationSystem
    {
        private Entity m_FarmSite, m_FarmArea;
        private string m_FarmOffer = "";
        private readonly Dictionary<Entity,float3[]> m_FarmShapes = new Dictionary<Entity,float3[]>();
        private readonly Dictionary<Entity,float3[]> m_ShoulderFarms = new Dictionary<Entity,float3[]>();
        private Entity m_ReviewedShoulder;

        private void ForgetFarmReview()
        {
            m_FarmSite = m_FarmArea = Entity.Null;
            m_FarmOffer = "";
            m_FarmShapes.Clear();
            m_ShoulderFarms.Clear();
            m_ReviewedShoulder=Entity.Null;
        }

        private bool SafeFarm(Entity e)
        {
            return PreparationLive(e) && EntityManager.HasComponent<Native>(e) &&
                EntityManager.HasComponent<Surface>(e) && EntityManager.HasBuffer<Node>(e) &&
                EntityManager.GetBuffer<Node>(e,true).Length >= 3 &&
                EntityManager.HasBuffer<Triangle>(e) && PlatName(PlatPrefab(e)) == "Agriculture Surface 01" &&
                (!EntityManager.HasComponent<SurfaceLayerData>(e) ||
                 EntityManager.GetComponentData<SurfaceLayerData>(e).m_Layer == SurfaceLayer.None) &&
                m_Surface.SurfaceRemovalBlock(e) == null;
        }

        private float3[] FarmNodes(Entity e)
        {
            var nodes = EntityManager.GetBuffer<Node>(e,true);
            var pts = new float3[nodes.Length];
            for (int i=0;i<pts.Length;++i) pts[i]=nodes[i].m_Position;
            return pts;
        }

        private void OfferFarmReview(PlatScan scan)
        {
            ForgetFarmReview();
            if (scan.ReviewOutline!=null || scan.LiveOutline!=null || scan.RegradeCheck ||
                !TryRead(scan.Site,out var project) || project.Phase!=PreparationPhase.Surveyed ||
                project.Area!=scan.Area || !EntityManager.HasBuffer<Triangle>(scan.Area)) return;
            var faces = Enumerable.Range(0,EntityManager.GetBuffer<Triangle>(scan.Area,true).Length)
                .Select(i=>ReadPlatTriangle(scan.Area,i)).Where(p=>p?.Length==3).ToArray();
            foreach(var f in scan.Features)
                if(f.Kind==PlatKind.SurfaceUnspecified && f.Name=="Agriculture Surface 01" &&
                   f.Source!=Entity.Null && !m_FarmShapes.ContainsKey(f.Source) && f.Polygon?.Length==3 &&
                   SafeFarm(f.Source))
                {
                    if(!m_ShoulderFarms.ContainsKey(f.Source)) m_ShoulderFarms.Add(f.Source,FarmNodes(f.Source));
                    if(faces.Any(face=>CapOverlap(face,f.Polygon))) m_FarmShapes.Add(f.Source,m_ShoulderFarms[f.Source]);
                }
            if(m_ShoulderFarms.Count==0) return;
            m_FarmSite=scan.Site; m_FarmArea=scan.Area;
            if(m_FarmShapes.Count==0) return;
            m_FarmOffer=string.Join(", ",m_FarmShapes.Keys.Select(e=>"#"+e.Index));
            Mod.log.Info($"AGRICULTURE_REVIEW site={scan.Site} eligible={m_FarmOffer}");
        }

        internal string FarmOffer(Entity site) => site==m_FarmSite && site==m_PlatSite &&
            m_PlatScan==null ? m_FarmOffer : "";

        internal string ReviewShoulderFarm(Entity site,string key)
        {
            if(site!=m_FarmSite || site!=m_PlatSite || m_PlatScan!=null)
                return "Survey this landfill again before reviewing the surface.";
            foreach(var pair in m_ShoulderFarms)
            {
                var e=pair.Key;
                if(key!=$"{e.Index}:{e.Version}" || !SafeFarm(e) || !pair.Value.SequenceEqual(FarmNodes(e))) continue;
                m_FarmShapes.Clear();
                m_FarmShapes.Add(e,pair.Value);
                m_ReviewedShoulder=e;
                m_FarmOffer=$"shoulder #{key}";
                return "Review the selected agriculture decoration in Pre-capping. Nothing has been removed.";
            }
            return "The selected surface changed or is protected. Nothing was removed.";
        }

        internal string ConfirmFarmRemoval(Entity site,string offer)
        {
            const string stop="No surfaces removed. Finish editing and conduct a new plat survey.";
            if(string.IsNullOrEmpty(offer) || offer!=FarmOffer(site) || !TryRead(site,out var project) ||
                project.Phase!=PreparationPhase.Surveyed || project.Area!=m_FarmArea ||
                !SurveyOutlineMatches(site,project.Area) || !EntityManager.HasBuffer<Triangle>(project.Area) ||
                EntityManager.HasComponent<LandfillOutwardConstructionWork>(site) ||
                EntityManager.HasComponent<LandfillRegradeWork>(site) ||
                !(World.GetExistingSystemManaged<Game.Tools.ToolSystem>()?.activeTool is Game.Tools.DefaultToolSystem) ||
                !m_Surface.NoCompetingTimedDefinitions(Entity.Null,true)) return stop;
            var faces=Enumerable.Range(0,EntityManager.GetBuffer<Triangle>(project.Area,true).Length)
                .Select(i=>ReadPlatTriangle(project.Area,i)).Where(p=>p?.Length==3).ToArray();
            foreach(var pair in m_FarmShapes)
            {
                var e=pair.Key;
                if(!SafeFarm(e) || !pair.Value.SequenceEqual(FarmNodes(e)) ||
                    !(e==m_ReviewedShoulder && m_FarmShapes.Count==1 && m_ShoulderFarms.ContainsKey(e)) &&
                    !Enumerable.Range(0,EntityManager.GetBuffer<Triangle>(e,true).Length)
                    .Select(i=>ReadPlatTriangle(e,i)).Any(p=>p?.Length==3 && faces.Any(face=>CapOverlap(face,p)))) return stop;
            }
            foreach(var e in m_FarmShapes.Keys) EntityManager.AddComponent<Deleted>(e);
            Mod.log.Info($"AGRICULTURE_CLEAR site={site} approved={offer}");
            ForgetFarmReview();
            m_PlatData=m_PlatGradeTerrain=m_PlatProfiles=m_LivePlatSurvey="";
            m_RecommendationSurveySite=Entity.Null;
            m_PlatMessage="Agriculture decoration removed. Conduct a new plat survey before choosing a grade.";
            return m_PlatMessage;
        }
    }
}
