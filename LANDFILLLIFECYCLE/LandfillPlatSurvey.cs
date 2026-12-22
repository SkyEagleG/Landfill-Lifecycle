using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Colossal.Collections;
using Colossal.Mathematics;
using Game.Areas;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using ZoneBlock = Game.Zones.Block;
using ZoneCell = Game.Zones.Cell;
using ZoneUtils = Game.Zones.ZoneUtils;

namespace LANDFILLLIFECYCLE
{
    public sealed partial class LandfillPreparationSystem
    {
        private const int PlatHitLimit = 12000;
        private const float PlatMargin = 96f;
        private const float WaterStep = 8f;
        private enum PlatKind
        {
            Building, Service, Road, Network, Utility, Zoning, Water, Parcel, Tile, SiteFence, Fence, Path,
            ZonedBuilding, LandfillBuilding, LandfillExtension, GarbageFacility, Park, Space, SurfaceAbove, SurfaceUnspecified,
            StandaloneFence
        }
        private enum PlatClearance { Protected, BuildingOwned, SelectedPerimeter, StandaloneFence, StandalonePath, StandaloneSurface }
        private struct PlatFeature
        {
            public Entity Source;
            public PlatKind Kind;
            public Bounds2 Bounds;
            public string Name;
            public float2[] Polygon;
            public PlatClearance Clearance;
            public float TerrainBlendWidth;
            public bool FacilityAccess;
        }

        private sealed class PlatScan
        {
            public readonly Dictionary<Entity,PlatClearance> SurfaceChecks = new Dictionary<Entity,PlatClearance>();
            public bool RegradeCheck;
            public Entity Site, Area;
            public uint Signature;
            public Bounds2 Bounds;
            public NativeList<PreparationHit<Entity>> Objects, Networks, Lanes, Zones;
            public NativeList<PreparationHit<AreaSearchItem>> Areas;
            public NativeList<Bounds2> Water;
            public JobHandle Handle;
            public List<PlatFeature> Features = new List<PlatFeature>();
            public readonly HashSet<Entity> SiteExtensions = new HashSet<Entity>();
            public Task<(string Payload, string Conflict, string Terrain, uint2 Obstacles)> Encoding;
            public GradeTerrainScan GradeTerrain;
            public List<float3> LiveOutline;
            public List<LandfillGradingProfile> LiveProfiles;
            public double LiveArea;
            public float2[] ReviewOutline;
            public LandfillPreparationDraft ReviewDraft;
            public LandfillGradingProfile[] ReviewProfiles;
            public LandfillGradingMound[] ReviewMounds;
            public LandfillGradingSubsection[] ReviewSubsections;
            public LandfillCornerFinish[] ReviewCornerFinish;
            public LandfillOutwardGradeCell[] ReviewOutwardCells;
            public double ReviewImportedVolume;
            public float3 ReviewTerrainScale, ReviewTerrainOffset;
            public int2 ReviewTerrainResolution;
            public bool ReviewMoundTerrainBlend = true;
#if LANDFILL_PREPARATION_TRIAL
            public bool ReviewFirstCorners;
            public bool ReviewMaskedPerimeter;
            public bool ReviewMaskedHybrid;
#endif
            public float2 ReviewInterior, ReviewRim;
            public int Group, Index, Cell, Done, Total;
            public int Progress = 8;
            public int LastProgress, LastDone;
            public double LastAdvanceSeconds;
            public bool WaterSampled, Completed;
            public bool ProtectBelowSurfaces;
#if LANDFILL_PREPARATION_TRIAL
            public List<float3> PhysicalOutline;
            public bool IgnoreSelectedCommittedCover;
#endif
            public HashSet<Entity> LateRails;
            public float LargestUiFrame, PeakStep;
            public readonly Stopwatch WallTime = Stopwatch.StartNew();

            public void Dispose()
            {
                Handle.Complete();
                if (Objects.IsCreated) Objects.Dispose();
                if (Networks.IsCreated) Networks.Dispose();
                if (Lanes.IsCreated) Lanes.Dispose();
                if (Zones.IsCreated) Zones.Dispose();
                if (Areas.IsCreated) Areas.Dispose();
                if (Water.IsCreated) Water.Dispose();
            }

            public void DisposeAfterGather()
            {
                if (Objects.IsCreated) Objects.Dispose(Handle);
                if (Networks.IsCreated) Networks.Dispose(Handle);
                if (Lanes.IsCreated) Lanes.Dispose(Handle);
                if (Zones.IsCreated) Zones.Dispose(Handle);
                if (Areas.IsCreated) Areas.Dispose(Handle);
                if (Water.IsCreated) Water.Dispose(Handle);
            }
        }

        private const double PlatSurveyTimeoutSeconds = 15;
        private PlatScan m_PlatScan;
        private readonly Dictionary<Entity, HashSet<Entity>> m_BorderTwins = new();

        internal IEnumerable<Entity> MatchingBorderTwins(Entity stock)
        {
            Entity area = PlatParent(stock);
            if (!m_BorderTwins.TryGetValue(area, out var twins) || !PreparationLive(stock) ||
                !EntityManager.HasComponent<Curve>(stock)) yield break;
            var curve = EntityManager.GetComponentData<Curve>(stock).m_Bezier;
            foreach (var twin in twins)
                if (twin != stock && PreparationLive(twin) && PlatParent(twin) == area &&
                    PlatPrefab(twin) == PlatPrefab(stock) && EntityManager.HasComponent<Game.Net.UtilityLane>(twin) &&
                    !EntityManager.HasComponent<Game.Net.ConnectionLane>(twin) && EntityManager.HasComponent<Curve>(twin) &&
                    (!EntityManager.HasBuffer<Game.Net.CutRange>(twin) || EntityManager.GetBuffer<Game.Net.CutRange>(twin,true).Length == 0) &&
                    LandfillCornerFenceHold.SameFootprint(curve, EntityManager.GetComponentData<Curve>(twin).m_Bezier))
                    yield return twin;
        }
        private Entity m_PlatSite;
        private uint m_PlatSignature;
        private uint2 m_RecommendationObstacles;
        private Entity m_RecommendationSurveySite;

        internal bool ReadRecommendationObstacles(Entity site, out uint2 stamp)
        {
            stamp = m_RecommendationObstacles;
            return site != Entity.Null && m_RecommendationSurveySite == site && m_PlatScan == null;
        }

        internal static uint2 RecommendationHash(string text, uint2? previous = null)
        {
            uint2 hash = previous ?? new uint2(2166136261u, 2246822519u);
            unchecked
            {
                foreach (char c in text)
                {
                    hash.x = (hash.x ^ c) * 16777619u;
                    hash.y = (hash.y ^ c) * 3266489917u;
                }
                hash.x = (hash.x ^ (uint)text.Length) * 16777619u;
                hash.y = (hash.y ^ (uint)text.Length) * 3266489917u;
            }
            return hash;
        }
        private string m_PlatData = "", m_PlatMessage = "", m_PlatGradeTerrain = "", m_LivePlatSurvey = "", m_PlatProfiles = "";
        private List<PlatFeature> m_OutwardSurveyFeatures;
        private LandfillGradingProfile[] m_PlatProfileSamples;
        internal string PlatReviewResult { get; private set; }
        internal string ReadPlatReview(Entity site) => m_PlatSite == site && m_PlatScan == null ? PlatReviewResult : null;
        private readonly Dictionary<Entity,string> m_ClearanceTargets = new Dictionary<Entity,string>();
        private readonly HashSet<Entity> m_CapConflicts = new HashSet<Entity>();
        internal bool CapConflict(Entity site, Entity surface) =>
            site == m_PlatSite && m_PlatScan == null && m_CapConflicts.Contains(surface);

        // Both footprints are already triangulated by Cities. Shared borders alone are safe.
        private static bool CapOverlap(float2[] a, float2[] b)
        {
            static bool Separates(float2[] p, float2[] q)
            {
                for (int i = 0; i < 3; i++)
                {
                    var edge = p[(i+1)%3] - p[i];
                    var axis = math.normalizesafe(new float2(-edge.y, edge.x));
                    float height = math.dot(axis, p[(i+2)%3] - p[i]);
                    float x = math.dot(axis, q[0]-p[i]), y = math.dot(axis, q[1]-p[i]), z = math.dot(axis, q[2]-p[i]);
                    if (math.min(math.max(0f,height),math.max(x,math.max(y,z))) -
                        math.max(math.min(0f,height),math.min(x,math.min(y,z))) <= .001f) return true;
                }
                return false;
            }
            return !Separates(a,b) && !Separates(b,a);
        }

        private string ReviewCapFootprint(PlatScan scan)
        {
            m_CapConflicts.Clear();
            if (!EntityManager.HasBuffer<Triangle>(scan.Area)) return "Resurvey the landfill. Its cover geometry is missing.";
            int count = EntityManager.GetBuffer<Triangle>(scan.Area,true).Length;
            var faces = new List<float2[]>(count);
            for (int i=0;i<count;i++)
            {
                var face = ReadPlatTriangle(scan.Area,i);
                if (face == null) return "Resurvey the landfill. Its cover geometry changed.";
                faces.Add(face);
            }
            if (faces.Count == 0) return "The landfill has no cover geometry yet. Wait and retry.";
            var seen = new HashSet<Entity>();
            var tiles = new List<int>();
            var blocked = new List<string>();
            foreach (var f in scan.Features)
            {
                var e = f.Source;
                if ((f.Kind != PlatKind.Tile && f.Kind != PlatKind.SurfaceAbove && f.Kind != PlatKind.SurfaceUnspecified)
                    || e == Entity.Null || seen.Contains(e) || f.Polygon?.Length != 3 ||
                    !faces.Any(face=>CapOverlap(face,f.Polygon))) continue;
                seen.Add(e);
                if (f.Kind == PlatKind.Tile) { tiles.Add(e.Index); continue; }
                bool ours = EntityManager.HasComponent<LandfillExteriorCover>(e) &&
                    EntityManager.GetComponentData<LandfillExteriorCover>(e).Facility == scan.Site;
                string protection = m_Surface.SurfaceRemovalBlock(e);
                bool native = EntityManager.HasComponent<Native>(e);
                Mod.log.Info($"CAP_PREFLIGHT site={scan.Site} target={e} name={f.Name} owner={PlatOwner(e)} native={native} sameExterior={ours} protection={protection ?? "none"}");
                if (ours || EntityManager.HasComponent<SurfaceLayerData>(e) &&
                    EntityManager.GetComponentData<SurfaceLayerData>(e).m_Layer == SurfaceLayer.Below) continue;
                string label = $"{f.Name} #{e.Index}";
                // Native agricultural decoration may overlap the base cap in older maps.
                // Only offer the same explicit, whole-surface removal as the native cover review.
                if (protection != null || scan.ReviewOutwardCells == null ||
                    native && (f.Name != "Agriculture Surface 01" || f.Kind != PlatKind.SurfaceUnspecified))
                    blocked.Add(label);
                else
                {
                    m_CapConflicts.Add(e);
                    m_ClearanceTargets[e] = "Cover overlap " + label;
                }
            }
            bool allow = m_Surface.TileOverrideEnabled(scan.Site);
            Mod.log.Info($"CAP_PREFLIGHT site={scan.Site} tiles={string.Join(",",tiles)} override={allow} removable={m_CapConflicts.Count} protected={blocked.Count}");
            if (tiles.Count > 0 && !allow)
                blocked.Insert(0,$"Buy the {tiles.Count} unpurchased tile(s) under the landfill or enable this site's Tile limit override in Development");
            if (blocked.Count == 0) return "";
            return "Capping blocked before grading. " + string.Join(". ",blocked.Take(4)) + "." +
                (m_CapConflicts.Count == 0 ? "" : $" {m_CapConflicts.Count} overlapping surface(s) also need your approval.");
        }
        internal Dictionary<Entity,string> BoundaryReview(Entity site) =>
            m_PlatSite == site && m_PlatScan == null ? new Dictionary<Entity,string>(m_ClearanceTargets) : new Dictionary<Entity,string>();

        private void FindBoundaryConflicts(PlatScan scan)
        {
            m_ClearanceTargets.Clear();
            if (scan.ReviewCornerFinish == null) return;
            foreach (var finish in scan.ReviewCornerFinish)
            {
                var ring = new List<float2>();
                foreach (var p in finish.Surface) ring.Add(p);
                if (ring.Count < 3) continue;
                foreach (var feature in scan.Features)
                {
                    if (feature.Source == Entity.Null || m_ClearanceTargets.ContainsKey(feature.Source) ||
                        feature.Clearance != PlatClearance.StandaloneSurface && feature.Clearance != PlatClearance.StandalonePath &&
                        feature.Clearance != PlatClearance.StandaloneFence || feature.Polygon == null) continue;
                    if (!feature.Polygon.Any(p=>LandfillOutwardCornerGrade.InsideRing(ring,p)) &&
                        !ring.Any(p=>PlatReceiverIntersects(feature,p,.01f)) && !Crosses(ring,feature.Polygon)) continue;
                    m_ClearanceTargets[feature.Source] = feature.Kind + " " + feature.Name + " #" + feature.Source.Index;
                }
            }
            static bool Crosses(List<float2> ring, float2[] poly)
            {
                for(int i=0;i<ring.Count;i++)
                for(int j=0;j<poly.Length;j++)
                {
                    var a=ring[i]; var b=ring[(i+1)%ring.Count];
                    var c=poly[j]; var d=poly[(j+1)%poly.Length];
                    if(CrossGradeVectors(b-a,c-a)*CrossGradeVectors(b-a,d-a)<0 &&
                       CrossGradeVectors(d-c,a-c)*CrossGradeVectors(d-c,b-c)<0) return true;
                }
                return false;
            }
        }
#if LANDFILL_PREPARATION_TRIAL
        private List<PlatFeature> m_PhysicalTrialFeatures;

        internal bool QueuePhysicalPlatSurvey(Entity site, Entity expectedArea, bool protectBelowSurfaces = false,
            bool ignoreSelectedCommittedCover = false)
        {
            if (m_PlatScan != null) return false;
            var outline = m_Surface.ReadGradingPolygon(site, out Entity area);
            if (area != expectedArea || outline.Count < 3 || outline.Count > 256) return false;
            var bounds = new Bounds2(outline[0].xz, outline[0].xz);
            foreach (var point in outline)
            {
                bounds.min = math.min(bounds.min, point.xz);
                bounds.max = math.max(bounds.max, point.xz);
            }
            if (math.cmax(bounds.max - bounds.min) > 1800f) return false;
            m_PhysicalTrialFeatures = null;
            m_PlatSite = site;
            m_PlatData = m_PlatMessage = m_PlatGradeTerrain = "";
            m_LivePlatSurvey = m_PlatProfiles = "";
            PlatReviewResult = null;
            m_PlatScan = new PlatScan { Site = site, Area = area, PhysicalOutline = outline, ProtectBelowSurfaces = protectBelowSurfaces,
                IgnoreSelectedCommittedCover = ignoreSelectedCommittedCover,
                Bounds = ExpandPreparationBounds(bounds, PlatMargin) };
            return true;
        }

        internal bool PhysicalTrialStripClear(Entity site, float2 center, float2 along, float2 across,
            float halfLength, float halfWidth, out string obstacle)
        {
            obstacle = "";
            if (m_PlatSite != site || m_PlatScan != null || m_PhysicalTrialFeatures == null) return false;
            foreach (var feature in m_PhysicalTrialFeatures)
            {
                if (feature.Clearance == PlatClearance.SelectedPerimeter ||
                    !PlatStripIntersects(feature, center, along, across, halfLength, halfWidth)) continue;
                obstacle = string.IsNullOrEmpty(feature.Name) ? feature.Kind.ToString() : feature.Name;
                return false;
            }
            return true;
        }

        internal bool PhysicalPerimeterCellClear(Entity site, float2 point, float clearance, out string obstacle)
        {
            obstacle = "";
            if (m_PlatSite != site || m_PlatScan != null || m_PhysicalTrialFeatures == null) return false;
            foreach (var feature in m_PhysicalTrialFeatures)
            {
                if (feature.Clearance == PlatClearance.SelectedPerimeter ||
                    !PlatReceiverIntersects(feature, point, clearance + math.max(4f, feature.TerrainBlendWidth))) continue;
                obstacle = string.IsNullOrEmpty(feature.Name) ? feature.Kind.ToString() : feature.Name;
                return false;
            }
            return true;
        }
#endif

        internal bool QueuePlatSurvey(Entity site, bool review = false, bool protectBelowSurfaces = false, bool regradeCheck = false)
        {
            if (m_PlatScan != null) return false;
            ForgetFarmReview();
            m_ClearanceTargets.Clear();
#if LANDFILL_PREPARATION_TRIAL
            m_PhysicalTrialFeatures = null;
#endif
            m_PlatMessage = "";
            m_RecommendationSurveySite = Entity.Null;
            PlatReviewResult = null;
            bool hasSurvey = ReadDraftSurvey(site, out var project, out uint signature, out _);
            if (!hasSurvey || !SurveyOutlineMatches(site, project.Area))
            {
                if (!review && !regradeCheck && hasSurvey && project.Phase != PreparationPhase.Surveyed)
                    return QueueLiveOutlineSurvey(site);
                m_PlatMessage = !hasSurvey ? "Record the current landfill outline before conducting a plat survey." :
                    project.Phase != PreparationPhase.Surveyed
                        ? "The landfill outline changed after grading began. The recorded plan still uses the previous boundary."
                        : "The landfill outline changed. Survey the resized boundary before choosing a grading plan.";
                m_PlatSite = site;
                m_PlatData = m_PlatGradeTerrain = "";
                m_LivePlatSurvey = m_PlatProfiles = "";
                return false;
            }
            var outline = EntityManager.GetBuffer<LandfillPreparationOutline>(site, true);
            var bounds = new Bounds2(outline[0].Position.xz, outline[0].Position.xz);
            foreach (var point in outline)
            {
                bounds.min = math.min(bounds.min, point.Position.xz);
                bounds.max = math.max(bounds.max, point.Position.xz);
            }
            if (m_PlatSite != site || m_PlatSignature != signature) m_PlatData = m_PlatGradeTerrain = m_PlatProfiles = "";
            m_LivePlatSurvey = "";
            m_PlatSite = site;
            if (math.cmax(bounds.max - bounds.min) > 1800f)
            {
                m_PlatMessage = "This lot exceeds the preview survey extent.";
                return false;
            }
            m_PlatScan = new PlatScan { Site = site, Area = project.Area, Signature = signature,
                Bounds = ExpandPreparationBounds(bounds, PlatMargin) };
            if (!review)
            {
                var points = new List<float3>(outline.Length);
                foreach (var point in outline) points.Add(point.Position);
                ConfigureGradeTerrain(m_PlatScan, bounds, points, sampleGrid: !regradeCheck);
            }
            if(!review&&!regradeCheck&&m_Closure.GetPhase(site)==LandfillLifecyclePhase.Closed){
                m_PlatScan.LateRails=m_Surface.LateRailIds(project.Area);
                m_OutwardSurveyFeatures=null;
            }
            m_PlatScan.ProtectBelowSurfaces = protectBelowSurfaces;
            m_PlatScan.RegradeCheck = regradeCheck;
            if (review)
            {
#if LANDFILL_PREPARATION_TRIAL
                m_PlatScan.ReviewMoundTerrainBlend =
                    World.GetExistingSystemManaged<LandfillPreparationTrial>()?.TestsMoundTerrainBlend(site) != true;
                m_PlatScan.ReviewFirstCorners =
                    World.GetExistingSystemManaged<LandfillPreparationTrial>()?.UsesFirstCornerTrial(site) == true;
                m_PlatScan.ReviewMaskedPerimeter =
                    World.GetExistingSystemManaged<LandfillPreparationTrial>()?.UsesPerimeterCornerTrial(site) == true;
                m_PlatScan.ReviewMaskedHybrid =
                    World.GetExistingSystemManaged<LandfillPreparationTrial>()?.UsesMixedHybridTrial(site) == true;
#endif
                m_PlatScan.ReviewOutline = new float2[outline.Length];
                for (int index = 0; index < outline.Length; index++) m_PlatScan.ReviewOutline[index] = outline[index].Position.xz;
                m_PlatScan.ReviewDraft = EntityManager.GetComponentData<LandfillPreparationDraft>(site);
                m_PlatScan.ReviewProfiles = ReadSurveyGradeProfiles(site);
                m_PlatScan.Bounds = BoundGradeSurvey(bounds,
                    math.max(PlatMargin, GradingSurveyRun(m_PlatScan.ReviewProfiles) + 8f));
                if (EntityManager.HasBuffer<LandfillGradingMound>(site))
                    m_PlatScan.ReviewMounds = EntityManager.GetBuffer<LandfillGradingMound>(site, true).AsNativeArray().ToArray();
                if (EntityManager.HasBuffer<LandfillGradingSubsection>(site))
                    m_PlatScan.ReviewSubsections = EntityManager.GetBuffer<LandfillGradingSubsection>(site, true).AsNativeArray().ToArray();
                if (EntityManager.HasBuffer<LandfillCornerFinish>(site))
                    m_PlatScan.ReviewCornerFinish = EntityManager.GetBuffer<LandfillCornerFinish>(site, true).AsNativeArray().ToArray();
                if (PlayerOutwardCellCount(site) > 0)
                {
                    if ((MixedShoulderEdge(site) >= 0 || HasIndependentShoulders(site)) &&
                        EntityManager.HasBuffer<LandfillGradingTopsoil>(site))
                    {
                        var quote = EntityManager.GetBuffer<LandfillGradingTopsoil>(site, true);
                        foreach (var line in quote) m_PlatScan.ReviewImportedVolume += line.Volume;
                    }
                    var terrain = World.GetExistingSystemManaged<TerrainSystem>().GetHeightData(waitForPending: true);
                    m_PlatScan.ReviewOutwardCells = EntityManager.GetBuffer<LandfillOutwardGradeCell>(site, true).AsNativeArray().ToArray();
                    m_PlatScan.ReviewTerrainScale = terrain.scale;
                    m_PlatScan.ReviewTerrainOffset = terrain.offset;
                    m_PlatScan.ReviewTerrainResolution = terrain.resolution.xz;
                }
                m_PlatScan.ReviewInterior = project.Interior.xz;
                m_PlatScan.ReviewRim = project.InnerRim.xz;
            }
            return true;
        }

        internal int PlatSurveyProgress => m_PlatScan?.Progress ?? 0;
        internal string PlatSurveyMessage(Entity selected) => m_PlatSite == selected ? m_PlatMessage : "";
        internal string ReadLivePlatSurvey(Entity site) => site == m_PlatSite ? m_LivePlatSurvey : "";
        internal string ReadCurrentPlatProfiles(Entity site, string draft)
        {
            string prefix = m_PlatSignature.ToString(CultureInfo.InvariantCulture) + ":";
            return site == m_PlatSite && m_PlatProfiles.Length > 0 && draft.StartsWith(prefix, StringComparison.Ordinal)
                ? m_PlatProfiles : ReadGradingProfiles(site);
        }

        internal LandfillGradingProfile[] ReadSurveyGradeProfiles(Entity site)
        {
            if (site == m_PlatSite && m_PlatProfiles.Length > 0 &&
                ReadDraftSurvey(site, out _, out uint signature, out _) && signature == m_PlatSignature)
                return m_PlatProfileSamples;
            return EntityManager.HasBuffer<LandfillGradingProfile>(site)
                ? EntityManager.GetBuffer<LandfillGradingProfile>(site, true).AsNativeArray().ToArray()
                : Array.Empty<LandfillGradingProfile>();
        }

        private bool QueueLiveOutlineSurvey(Entity site)
        {
            m_PlatSite = site;
            m_PlatData = m_PlatGradeTerrain = m_PlatProfiles = m_LivePlatSurvey = "";
            try
            {
                var outline = m_Surface.ReadGradingPolygon(site, out Entity area);
                if (outline.Count < 3 || outline.Count > 256)
                    throw new InvalidOperationException("The resized outline is outside the survey limits.");
                var bounds = new Bounds2(outline[0].xz, outline[0].xz);
                foreach (var point in outline)
                {
                    bounds.min = math.min(bounds.min, point.xz);
                    bounds.max = math.max(bounds.max, point.xz);
                }
                if (math.cmax(bounds.max - bounds.min) > 1800f)
                    throw new InvalidOperationException("The resized lot exceeds the survey extent.");
                m_PlatScan = new PlatScan
                {
                    Site = site, Area = area, LiveOutline = outline, LiveArea = m_Surface.ConversionArea(site)
                };
                ConfigureGradeTerrain(m_PlatScan, bounds, outline);
                return true;
            }
            catch (InvalidOperationException error)
            {
                m_PlatMessage = error.Message;
                return false;
            }
        }
        internal string ReadPlatSurvey(Entity selected, string draft)
        {
            if (selected != m_PlatSite || m_PlatData.Length == 0) return "";
            string prefix = m_PlatSignature.ToString(CultureInfo.InvariantCulture) + ":";
            return draft.StartsWith(prefix, StringComparison.Ordinal) ? m_PlatData : "";
        }

        private void ConfigureGradeTerrain(PlatScan scan, Bounds2 bounds, List<float3> outline, bool sampleGrid = true)
        {
            scan.LiveProfiles = CollectGradingProfiles(outline, waitForPending: false);
            float run = GradingSurveyRun(scan.LiveProfiles);
            if (sampleGrid) scan.GradeTerrain = new GradeTerrainScan(outline, run);
            scan.Bounds = BoundGradeSurvey(bounds, math.max(PlatMargin, run + 8f));
        }

        private Bounds2 BoundGradeSurvey(Bounds2 bounds, float margin)
        {
            var expanded = ExpandPreparationBounds(bounds, margin);
            var terrain = World.GetOrCreateSystemManaged<TerrainSystem>().GetHeightData(waitForPending: false);
            if (!terrain.isCreated || math.any(terrain.scale.xz <= 0f)) return expanded;
            return new Bounds2(math.max(expanded.min, 1f / terrain.scale.xz - terrain.offset.xz),
                math.min(expanded.max, (terrain.resolution.xz - 2) / terrain.scale.xz - terrain.offset.xz));
        }

        internal void UpdatePlatSurvey()
        {
            var scan = m_PlatScan;
            if (scan == null) return;
            scan.LargestUiFrame = math.max(scan.LargestUiFrame, UnityEngine.Time.unscaledDeltaTime * 1000f);
            var timer = Stopwatch.StartNew();
            try
            {
                double elapsed = scan.WallTime.Elapsed.TotalSeconds;
                if (scan.Progress != scan.LastProgress || scan.Done != scan.LastDone)
                {
                    scan.LastProgress = scan.Progress;
                    scan.LastDone = scan.Done;
                    scan.LastAdvanceSeconds = elapsed;
                }
                // Allow slow frames while the bounded survey is making progress.
                if (elapsed >= 90 || elapsed - scan.LastAdvanceSeconds >= PlatSurveyTimeoutSeconds)
                    throw new TimeoutException("The survey timed out. Retry the survey.");
                if (scan.Progress == 8)
                {
                    SchedulePlatGather(scan);
                    scan.Progress = 18;
                    return;
                }
                if (!scan.Handle.IsCompleted) return;
                if (scan.Progress == 18)
                {
                    scan.Handle.Complete();
                    if (scan.Objects.Length >= PlatHitLimit || scan.Networks.Length >= PlatHitLimit ||
                        scan.Lanes.Length >= PlatHitLimit || scan.Zones.Length >= PlatHitLimit || scan.Areas.Length >= PlatHitLimit)
                        throw new InvalidOperationException("The nearby feature index exceeded the survey limit.");
                    scan.Total = scan.Objects.Length + scan.Networks.Length + scan.Lanes.Length +
                        scan.Areas.Length + scan.Zones.Length + scan.Water.Length;
                    scan.Progress = 25;
                }
                if (scan.Encoding == null)
                {
                    // The clock bounds main-thread work even if a single zone block has many cells.
                    for (int count = 0; scan.Group < 6 && count < 192 && timer.Elapsed.TotalMilliseconds < 1.5; count++)
                        ReadNextPlatFeature(scan);
                    if (scan.Group < 6)
                    {
                        scan.Progress = 25 + Math.Min(64, 64 * scan.Done / Math.Max(1, scan.Total));
                        return;
                    }
                    if (scan.RegradeCheck)
                    {
                        if (!PlatOutlineStillMatches(scan))
                            throw new InvalidOperationException("The outline changed during the reset survey. Survey the current layout again.");
                        m_RegradeSurveyComplete = scan.Site == m_RegradeSurvey && scan.WaterSampled;
                        m_OutwardSurveyFeatures = m_RegradeSurveyComplete ? scan.Features : null;
                        scan.Completed = m_RegradeSurveyComplete;
                        m_PlatScan = null;
                        scan.Dispose();
                        return;
                    }
                    if (scan.GradeTerrain != null && !ReadGradeTerrainStep(scan.GradeTerrain, timer))
                    {
                        scan.Progress = scan.GradeTerrain.Progress;
                        return;
                    }
                    scan.Progress = 98;
                    scan.Encoding = Task.Run(() =>
                    {
                        string payload = EncodePlatSurvey(scan, out var obstacles);
                        return (payload, ReviewPlatChoices(scan), EncodeGradeTerrain(scan.GradeTerrain), obstacles);
                    });
                    return;
                }
                if (!scan.Encoding.IsCompleted) return;
                if (!PlatOutlineStillMatches(scan))
                    throw new InvalidOperationException("The outline changed during the scan. Survey the current layout again.");
                var result = scan.Encoding.GetAwaiter().GetResult();
                m_OutwardSurveyFeatures = scan.LiveOutline == null && scan.GradeTerrain != null && scan.WaterSampled
                    ? scan.Features : null;
                if (scan.LiveOutline == null)
                {
                    m_PlatData = result.Payload;
                    if (scan.GradeTerrain != null)
                    {
                        m_PlatGradeTerrain = result.Terrain;
                        m_PlatProfiles = EncodeGradingProfiles(scan.LiveProfiles);
                        m_PlatProfileSamples = scan.LiveProfiles.ToArray();
                    }
                }
                else
                    m_LivePlatSurvey = EncodeLivePlatSurvey(scan, result.Payload, result.Terrain);
#if LANDFILL_PREPARATION_TRIAL
                if (scan.PhysicalOutline != null || scan.ProtectBelowSurfaces && scan.ReviewOutline != null ||
                    World.GetExistingSystemManaged<LandfillPreparationTrial>()?.OffersAutomaticOutwardGrade(scan.Site) == true)
                    m_PhysicalTrialFeatures = scan.Features;
#endif
                if (scan.ReviewOutline != null)
                {
                    FindBoundaryConflicts(scan);
                    PlatReviewResult = ReviewCapFootprint(scan);
                    // Keep the whole-surface confirmation. Only actual polygon overlap
                    // enters the list, never the terrain blend padding around it.
                    foreach(var target in m_ClearanceTargets.Keys)
                        if(scan.SurfaceChecks.TryGetValue(target,out var check) && check==PlatClearance.StandaloneSurface &&
                            m_Surface.SurfaceRemovalBlock(target)==null &&
                            (IsStandalonePlatAsset(target) || SafeFarm(target))) m_CapConflicts.Add(target);
                    if (PlatReviewResult.Length == 0) PlatReviewResult = result.Conflict;
                    if (PlatReviewResult.Length == 0 && scan.ReviewOutwardCells != null)
                    {
                        var terrain = World.GetExistingSystemManaged<TerrainSystem>().GetHeightData(waitForPending: true);
                        bool interior = UsesInteriorGrade(scan.ReviewDraft);
                        bool mixed = RecordedShoulderEdge(scan.ReviewDraft, scan.ReviewSubsections?.Length > 0) >= 0 ||
                            IndependentShoulderCount(scan.ReviewDraft) > 0;
                        long? imported = interior ? 0L : mixed
                            ? (long)Math.Round(scan.ReviewImportedVolume * terrain.scale.x * terrain.scale.y * terrain.scale.z) : null;
                        PlatReviewResult = !terrain.isCreated || math.any(terrain.scale != scan.ReviewTerrainScale) ||
                            math.any(terrain.offset != scan.ReviewTerrainOffset) || math.any(terrain.resolution.xz != scan.ReviewTerrainResolution)
                            ? "The terrain grid changed during review."
                            : ReviewOutwardGround(scan.ReviewOutwardCells, interior ? default : scan.ReviewCornerFinish[0],
                                ref terrain, scan.Features, out _, imported);
                        if (PlatReviewResult.Length == 0 && mixed)
                            for (int i = 1; i < scan.ReviewCornerFinish.Length && PlatReviewResult.Length == 0; i++)
                                PlatReviewResult = ReviewOutwardGround(scan.ReviewOutwardCells, scan.ReviewCornerFinish[i],
                                    ref terrain, scan.Features, out _, imported);
                    }
                }
                if (scan.ReviewOutwardCells != null && PlatReviewResult == "" && m_ClearanceTargets.Count == 0 &&
                    EntityManager.HasComponent<LandfillOutwardConstructionWork>(scan.Site))
                    StageParkRecord(scan);
                OfferFarmReview(scan);
                m_PlatSignature = scan.Signature;
                if (scan.LiveOutline == null && scan.ReviewOutline == null && scan.WaterSampled && result.Terrain.Length > 0)
                {
                    m_RecommendationObstacles = result.Obstacles;
                    m_RecommendationSurveySite = scan.Site;
                }
                scan.Completed = true;
                m_PlatMessage = $"Plat survey complete. {scan.Features.Count:N0} constraint footprints mapped." +
                    (scan.LiveOutline != null ? " Showing the resized boundary. The approved grade still uses the previous boundary." : "") +
                    (scan.WaterSampled ? "" : " Water data was unavailable.");
                m_PlatScan = null;
                scan.Dispose();
            }
            catch (Exception error)
            {
                m_PlatScan = null;
                m_OutwardSurveyFeatures = null;
                m_PlatMessage = "Plat survey stopped. " + error.Message;
                if (scan.ReviewOutline != null) PlatReviewResult = "The current site survey could not be completed. " + error.Message;
                if (scan.Handle.IsCompleted) scan.Dispose();
                else scan.DisposeAfterGather();
                Mod.log.Warn(m_PlatMessage);
            }
            finally
            {
                scan.PeakStep = math.max(scan.PeakStep, (float)timer.Elapsed.TotalMilliseconds);
                if (m_PlatScan == null)
                    Mod.log.Info(FormattableString.Invariant($"PLAT SURVEY site={scan.Site} complete={scan.Completed} resetCheck={scan.RegradeCheck} features={scan.Features.Count} elapsedMs={scan.WallTime.Elapsed.TotalMilliseconds:F1} maxUiStepMs={scan.PeakStep:F2} maxObservedFrameMs={scan.LargestUiFrame:F2}"));
            }
        }

        internal void ResetPlatSurvey()
        {
            m_OutwardSurveyFeatures = null;
            m_PlatScan?.Dispose();
            m_PlatScan = null;
            m_PlatSite = m_RecommendationSurveySite = Entity.Null;
            m_PlatData = m_PlatMessage = m_PlatGradeTerrain = "";
            m_LivePlatSurvey = m_PlatProfiles = "";
            m_PlatProfileSamples = null;
            PlatReviewResult = null;
#if LANDFILL_PREPARATION_TRIAL
            m_PhysicalTrialFeatures = null;
#endif
        }

        private bool PlatOutlineStillMatches(PlatScan scan)
        {
            if (scan.LiveOutline != null)
                return m_Surface.PreparationOutlineMatches(scan.Site, scan.Area, scan.LiveOutline);
#if LANDFILL_PREPARATION_TRIAL
            if (scan.PhysicalOutline != null)
                return m_Surface.PreparationOutlineMatches(scan.Site, scan.Area, scan.PhysicalOutline);
#endif
            return ReadDraftSurvey(scan.Site, out var project, out uint signature, out _) &&
                signature == scan.Signature && SurveyOutlineMatches(scan.Site, project.Area);
        }

        private static string EncodeLivePlatSurvey(PlatScan scan, string map, string terrain)
        {
            var output = new StringBuilder(FormattableString.Invariant($"{{\"area\":{scan.LiveArea:R},\"outline\":["));
            for (int index = 0; index < scan.LiveOutline.Count; index++)
            {
                if (index != 0) output.Append(',');
                AppendPoint(output, scan.LiveOutline[index]);
            }
            return output.Append("],\"profiles\":").Append(EncodeGradingProfiles(scan.LiveProfiles))
                .Append(",\"terrain\":").Append(terrain.Length == 0 ? "null" : terrain)
                .Append(",\"map\":").Append(map).Append('}').ToString();
        }

        private static string ReviewPlatChoices(PlatScan scan)
        {
            var outline = scan.ReviewOutline;
            if (outline == null) return "";
            string frontageIssue = FrontageGradeIssue(scan.ReviewDraft, outline, scan.Features);
            if (frontageIssue.Length > 0) return frontageIssue;
            if (scan.ReviewOutwardCells != null)
            {
                bool interior = UsesInteriorGrade(scan.ReviewDraft);
                int shoulder = RecordedShoulderEdge(scan.ReviewDraft, scan.ReviewSubsections?.Length > 0);
                int independent = IndependentShoulderCount(scan.ReviewDraft);
                int surfaces = scan.ReviewSubsections?.Length > 0 && UsesExteriorSubsections(scan.ReviewDraft)
                    ? ExteriorSubsectionEdges(scan.ReviewDraft).Count() + scan.ReviewSubsections.Length
                    : shoulder >= 0 ? 1 : math.max(1, independent);
                if (!scan.WaterSampled || math.any(scan.ReviewTerrainScale <= 0) ||
                    !interior && scan.ReviewCornerFinish?.Length != surfaces)
                    return "The saved grade needs a new survey with terrain and water data.";
                foreach (var cell in scan.ReviewOutwardCells)
                {
                    if (math.any(cell.Pixel < 1) || math.any(cell.Pixel >= scan.ReviewTerrainResolution - 1))
                        return "The saved grade leaves the native terrain grid.";
                    float2 point = (float2)cell.Pixel / scan.ReviewTerrainScale.xz - scan.ReviewTerrainOffset.xz;
                    if (math.any(point < scan.Bounds.min) || math.any(point > scan.Bounds.max))
                        return "The saved grade leaves the new survey.";
                }
                // The native shoulder fence is checked against the actual saved cells and route below.
                return interior || shoulder >= 0 || independent > 0 ? "" : ReviewCornerFinish(scan);
            }
            float area = 0f;
            for (int edge = 0; edge < outline.Length; edge++)
            {
                float2 a = outline[edge], b = outline[(edge + 1) % outline.Length];
                area += a.x * b.y - a.y * b.x;
            }
            for (int edge = 0; edge < outline.Length; edge++)
            {
                int treatment = scan.ReviewDraft.Choices[edge * 3];
                if (treatment == 0) continue;
                string conflict = ReviewPlatTreatment(edge, treatment, scan.ReviewDraft.Choices[edge * 3 + 1],
                    scan.ReviewDraft.Choices[edge * 3 + 2], scan.ReviewMounds);
                if (conflict.Length > 0) return conflict;
            }
            if (scan.ReviewSubsections != null)
                foreach (var section in scan.ReviewSubsections)
                {
                    var mounds = new LandfillGradingMound[section.Mounds.Length];
                    for (int i = 0; i < mounds.Length; i++)
                        mounds[i] = new LandfillGradingMound { Edge = section.Edge, Millimetres = section.Mounds[i] };
                    int treatment = scan.ReviewDraft.Choices[section.Edge * 3];
                    string conflict = ReviewPlatTreatment(section.Edge, treatment, section.Width, section.Range, mounds);
                    if (conflict.Length > 0) return conflict;
                }
            return ReviewCornerFinish(scan);

            string ReviewPlatTreatment(int edge, int treatment, int widthCode, int packed, LandfillGradingMound[] mounds)
            {
                float2 a = outline[edge], b = outline[(edge + 1) % outline.Length];
                float length = math.distance(a, b);
                if (length < 0.1f) return "";
                float2 along = (b - a) / length;
                float2 inward = new float2(-along.y, along.x) * (area < 0 ? -1 : 1);
                ReadGradingEdgeRange(packed, length, out float start, out float end);
                bool firstCorners = false;
#if LANDFILL_PREPARATION_TRIAL
                firstCorners = scan.ReviewFirstCorners;
#endif
                if (!firstCorners && (scan.ReviewSubsections?.Length > 0 || treatment == 3 && DraftRatio(widthCode) > 0 && packed / 6 == 0))
                {
                    start = math.max(start, LandfillGradingSubsection.CornerSetback);
                    end = math.min(end, length - LandfillGradingSubsection.CornerSetback);
                    if (end <= start) return $"Edge {edge + 1} needs clear space beyond its corners.";
                }
                float2 center = a + along * ((start + end) / 2f);
                float halfLength = (end - start) / 2f - (firstCorners ? 0f : math.min(3f, (end - start) * 0.12f));
                int ratio = DraftRatio(widthCode);
                float width = 8f * (widthCode + 1);
                if (ratio > 0)
                {
                    if (!ReadInwardGradeRise(scan.ReviewProfiles, edge, start, end, out float rise))
                        return $"Edge {edge + 1} needs a fresh height survey.";
                    width = ratio * rise;
                    float sideRun = treatment == 4 ? width / 2f : width;
                    if (sideRun > MaxGradeRun) return $"Edge {edge + 1} needs more than {MaxGradeRun:F0} m of run on one side.";
                }
                int destination = packed % 6;
                bool checkReceiver = ratio == 0 && (treatment == 3 || (treatment == 4 && destination != 3));
                float2 receiver = destination == 1 || destination == 5 ? scan.ReviewRim : scan.ReviewInterior;
                float inside = treatment == 1 ? 4f : treatment == 3 ? width : treatment == 4 ? width / 2f : 0f;
                float outside = treatment == 2 ? width : treatment == 4 ? width / 2f : 0f;
                foreach (var feature in scan.Features)
                {
                    if (feature.Clearance == PlatClearance.SelectedPerimeter ||
                        scan.ReviewCornerFinish?.Length>0 && feature.Clearance==PlatClearance.StandaloneSurface) continue;
                    bool gradeWholeStrip = true;
                    bool gradeWholeShoulder = true;
#if LANDFILL_PREPARATION_TRIAL
                    gradeWholeStrip = !scan.ReviewMaskedPerimeter;
                    // The recorded hybrid mask is verified cell by cell against the live survey before any write.
                    gradeWholeShoulder = !scan.ReviewMaskedHybrid;
#endif
                    if (checkReceiver && PlatReceiverIntersects(feature, receiver) ||
                        gradeWholeStrip && inside > 0 && PlatStripIntersects(feature, center + inward * (inside / 2f), along, inward, halfLength, inside / 2f) ||
                        gradeWholeShoulder && outside > 0 && PlatStripIntersects(feature, center - inward * (outside / 2f), along, inward, halfLength, outside / 2f))
                    {
                        string name = string.IsNullOrEmpty(feature.Name) ? feature.Kind.ToString() : feature.Name;
                        return $"{name} affects the saved treatment or receiving area for Edge {edge + 1}.";
                    }
                    if (ratio > 0 && mounds != null)
                        foreach (var mound in mounds)
                            if (mound.Edge == edge && PlatReceiverIntersects(feature, mound.Center,
                                mound.Radius + (scan.ReviewMoundTerrainBlend ? math.max(4f, feature.TerrainBlendWidth) : 4f)))
                                return feature.TerrainBlendWidth > 4f &&
                                    !PlatReceiverIntersects(feature, mound.Center, mound.Radius + 4f) ?
                                    $"{feature.Name} terrain smoothing overlaps a saved mound for Edge {edge + 1}." :
                                    $"{feature.Name} affects a saved mound for Edge {edge + 1}.";
                }
                return "";
            }
        }

        private static string ReviewCornerFinish(PlatScan scan)
        {
            if (scan.ReviewCornerFinish == null) return "";
            foreach (var corner in scan.ReviewCornerFinish)
            {
                foreach (float2 point in corner.Fence)
                    if (math.any(point < scan.Bounds.min) || math.any(point > scan.Bounds.max))
                        return $"The saved fence for Corner {corner.Node + 1} leaves the new survey.";
                foreach (var feature in scan.Features)
                {
                    if (feature.Clearance == PlatClearance.SelectedPerimeter ||
                        feature.Clearance==PlatClearance.StandaloneSurface) continue;
                    string name = string.IsNullOrEmpty(feature.Name) ? feature.Kind.ToString() : feature.Name;
                    for (int i = 1; i < corner.Fence.Length; i++)
                    {
                        float2 a = corner.Fence[i - 1], b = corner.Fence[i];
                        float2 along = math.normalizesafe(b - a);
                        if (PlatStripIntersects(feature, (a + b) * .5f, along, new float2(-along.y, along.x),
                            math.distance(a, b) * .5f + .25f, .25f))
                            return $"{name} affects the saved fence for Corner {corner.Node + 1}.";
                    }
                    for (int i = 2; i < corner.Surface.Length; i++)
                        if (PlatCornerTriangleIntersects(feature, corner.Surface[0], corner.Surface[i - 1], corner.Surface[i]))
                            return $"{name} affects the saved surface for Corner {corner.Node + 1}.";
                }
            }
            return "";
        }

        private static bool PlatCornerTriangleIntersects(PlatFeature feature, float2 a, float2 b, float2 c)
        {
            if (math.any(math.min(a, math.min(b, c)) > feature.Bounds.max) ||
                math.any(math.max(a, math.max(b, c)) < feature.Bounds.min)) return false;
            float2[] polygon = feature.Polygon;
            if (polygon == null)
            {
                float2 min = feature.Bounds.min, max = feature.Bounds.max;
                polygon = new[] { min, new float2(max.x, min.y), max, new float2(min.x, max.y) };
            }

            if (SeparatedByTriangleSide(b - a) || SeparatedByTriangleSide(c - b) || SeparatedByTriangleSide(a - c))
                return false;
            for (int i = 0; i < polygon.Length; i++)
                if (SeparatedByTriangleSide(polygon[(i + 1) % polygon.Length] - polygon[i])) return false;
            return true;

            bool SeparatedByTriangleSide(float2 side)
            {
                if (math.lengthsq(side) < .000001f) return false;
                var axis = math.normalize(new float2(-side.y, side.x));
                float low = math.min(math.dot(a, axis), math.min(math.dot(b, axis), math.dot(c, axis)));
                float high = math.max(math.dot(a, axis), math.max(math.dot(b, axis), math.dot(c, axis)));
                return !PlatAxisOverlaps(polygon, axis * ((low + high) * .5f), axis, (high - low) * .5f);
            }
        }

        private static bool PlatReceiverIntersects(PlatFeature feature, float2 receiver, float radius = 8f)
        {
            float radiusSq = radius * radius;
            if (math.distancesq(receiver, math.clamp(receiver, feature.Bounds.min, feature.Bounds.max)) >= radiusSq) return false;
            if (feature.Polygon == null) return true;
            int signs = 0;
            for (int index = 0; index < feature.Polygon.Length; index++)
            {
                float2 a = feature.Polygon[index], b = feature.Polygon[(index + 1) % feature.Polygon.Length];
                float2 delta = b - a, offset = receiver - a;
                float t = math.saturate(math.dot(offset, delta) / math.max(0.00001f, math.lengthsq(delta)));
                if (math.lengthsq(offset - delta * t) < radiusSq) return true;
                signs |= delta.x * offset.y - delta.y * offset.x < 0 ? 1 : 2;
            }
            return signs != 3;
        }

        private static bool PlatStripIntersects(PlatFeature feature, float2 center, float2 along, float2 across, float length, float width)
        {
            Bounds2 bounds = feature.Bounds;
            float2 offset = (bounds.min + bounds.max) / 2f - center;
            float2 extent = (bounds.max - bounds.min) / 2f;
            if (!math.all(math.abs(offset) < extent + math.abs(along) * length + math.abs(across) * width)) return false;
            if (feature.Polygon == null)
                return math.abs(math.dot(offset, along)) < length + math.dot(extent, math.abs(along)) &&
                    math.abs(math.dot(offset, across)) < width + math.dot(extent, math.abs(across));
            if (!PlatAxisOverlaps(feature.Polygon, center, along, length) ||
                !PlatAxisOverlaps(feature.Polygon, center, across, width)) return false;
            for (int index = 0; index < feature.Polygon.Length; index++)
            {
                float2 side = feature.Polygon[(index + 1) % feature.Polygon.Length] - feature.Polygon[index];
                if (math.lengthsq(side) < 0.0001f) continue;
                float2 axis = math.normalize(new float2(-side.y, side.x));
                float reach = length * math.abs(math.dot(axis, along)) + width * math.abs(math.dot(axis, across));
                if (!PlatAxisOverlaps(feature.Polygon, center, axis, reach)) return false;
            }
            return true;
        }

        private static bool PlatAxisOverlaps(float2[] polygon, float2 center, float2 axis, float reach)
        {
            float min = float.PositiveInfinity, max = float.NegativeInfinity;
            foreach (float2 point in polygon)
            {
                float distance = math.dot(point - center, axis);
                min = math.min(min, distance);
                max = math.max(max, distance);
            }
            const float contactTolerance = 0.01f;
            return min < reach - contactTolerance && max > -reach + contactTolerance;
        }

        private static NativeList<T> PlatList<T>() where T : unmanaged => new NativeList<T>(256, Allocator.Persistent);

        private void SchedulePlatGather(PlatScan scan)
        {
            scan.Objects = PlatList<PreparationHit<Entity>>();
            scan.Networks = PlatList<PreparationHit<Entity>>();
            scan.Lanes = PlatList<PreparationHit<Entity>>();
            scan.Zones = PlatList<PreparationHit<Entity>>();
            scan.Areas = PlatList<PreparationHit<AreaSearchItem>>();
            scan.Water = PlatList<Bounds2>();
            if (EntityManager.HasBuffer<Game.Buildings.InstalledUpgrade>(scan.Site))
                foreach (var upgrade in EntityManager.GetBuffer<Game.Buildings.InstalledUpgrade>(scan.Site, true))
                    if (upgrade.m_Upgrade != scan.Site && PreparationLive(upgrade.m_Upgrade) &&
                        IsPlatBuildingExtension(upgrade.m_Upgrade, PlatPrefab(upgrade.m_Upgrade)))
                        scan.SiteExtensions.Add(upgrade.m_Upgrade);
            // Some installed upgrades are absent from the standalone object search tree.
            AddPlatSiteBuilding(scan, scan.Site, PlatKind.LandfillBuilding);
            foreach (var extension in scan.SiteExtensions)
                AddPlatSiteBuilding(scan, extension, PlatKind.LandfillExtension);
            var objects = World.GetOrCreateSystemManaged<Game.Objects.SearchSystem>();
            var networks = World.GetOrCreateSystemManaged<Game.Net.SearchSystem>();
            var zones = World.GetOrCreateSystemManaged<Game.Zones.SearchSystem>();
            var areas = World.GetOrCreateSystemManaged<Game.Areas.SearchSystem>();
            var water = World.GetOrCreateSystemManaged<WaterSystem>();
            var objectTree = objects.GetStaticSearchTree(true, out var objectReady);
            var networkTree = networks.GetNetSearchTree(true, out var networkReady);
            var laneTree = networks.GetLaneSearchTree(true, out var laneReady);
            var zoneTree = zones.GetSearchTree(true, out var zoneReady);
            var areaTree = areas.GetSearchTree(true, out var areaReady);
            var surface = water.GetSurfaceData(out var waterReady);
            scan.WaterSampled = surface.isCreated && surface.hasDepths;
            var ready = JobHandle.CombineDependencies(JobHandle.CombineDependencies(objectReady, networkReady, laneReady),
                JobHandle.CombineDependencies(zoneReady, areaReady));
            JobHandle gather = new PlatGather
            {
                Survey = scan.Bounds, Objects = objectTree, Networks = networkTree, Lanes = laneTree,
                Zones = zoneTree, Areas = areaTree,
                ObjectHits = scan.Objects, NetworkHits = scan.Networks, LaneHits = scan.Lanes,
                ZoneHits = scan.Zones, AreaHits = scan.Areas,
            }.Schedule(ready);
            scan.Handle = gather;
            objects.AddStaticSearchTreeReader(gather);
            networks.AddNetSearchTreeReader(gather);
            networks.AddLaneSearchTreeReader(gather);
            zones.AddSearchTreeReader(gather);
            areas.AddSearchTreeReader(gather);
            if (scan.WaterSampled)
            {
                var sample = new PlatWaterGather { Survey = scan.Bounds, Surface = surface, WaterHits = scan.Water }.Schedule(waterReady);
                scan.Handle = JobHandle.CombineDependencies(gather, sample);
                water.AddSurfaceReader(sample);
            }
        }

        private struct PlatGather : IJob
        {
            public Bounds2 Survey;
            [ReadOnly] public NativeQuadTree<Entity, QuadTreeBoundsXZ> Objects, Networks, Lanes;
            [ReadOnly] public NativeQuadTree<Entity, Bounds2> Zones;
            [ReadOnly] public NativeQuadTree<AreaSearchItem, QuadTreeBoundsXZ> Areas;
            public NativeList<PreparationHit<Entity>> ObjectHits, NetworkHits, LaneHits, ZoneHits;
            public NativeList<PreparationHit<AreaSearchItem>> AreaHits;

            public void Execute()
            {
                var hits = new PreparationNearby<Entity> { Survey = Survey, Hits = ObjectHits, Limit = PlatHitLimit };
                Objects.Iterate(ref hits);
                hits.Hits = NetworkHits;
                Networks.Iterate(ref hits);
                hits.Hits = LaneHits;
                Lanes.Iterate(ref hits);
                hits.Hits = ZoneHits;
                Zones.Iterate(ref hits);
                // Area search can store several triangles per entity. Classification deduplicates the published bounds.
                var parcels = new PreparationNearby<AreaSearchItem> { Survey = Survey, Hits = AreaHits, Limit = PlatHitLimit };
                Areas.Iterate(ref parcels);
            }
        }

        private struct PlatWaterGather : IJob
        {
            public Bounds2 Survey;
            [ReadOnly] public WaterSurfaceData<SurfaceWater> Surface;
            public NativeList<Bounds2> WaterHits;

            public void Execute()
            {
                for (float z = Survey.min.y; z < Survey.max.y; z += WaterStep)
                {
                    float start = float.NaN;
                    for (float x = Survey.min.x; x < Survey.max.x; x += WaterStep)
                    {
                        float sampleX = (x + math.min(x + WaterStep, Survey.max.x)) * .5f;
                        float sampleZ = (z + math.min(z + WaterStep, Survey.max.y)) * .5f;
                        bool wet = WaterUtils.SampleDepth(ref Surface, new float3(sampleX, 0, sampleZ)) > 0.1f;
                        if (wet && math.isnan(start)) start = x;
                        if (!wet && !math.isnan(start))
                        {
                            WaterHits.Add(new Bounds2(new float2(start, z), new float2(x, z + WaterStep)));
                            start = float.NaN;
                        }
                    }
                    if (!math.isnan(start)) WaterHits.Add(new Bounds2(new float2(start, z), new float2(Survey.max.x, z + WaterStep)));
                }
            }
        }

        private void ReadNextPlatFeature(PlatScan scan)
        {
            int length = scan.Group == 0 ? scan.Objects.Length : scan.Group == 1 ? scan.Networks.Length :
                scan.Group == 2 ? scan.Lanes.Length : scan.Group == 3 ? scan.Areas.Length : scan.Group == 4 ? scan.Zones.Length : scan.Water.Length;
            if (scan.Index >= length)
            {
                scan.Group++;
                scan.Index = 0;
                return;
            }
            if (scan.Group == 4 && !ReadPlatZoneCell(scan, scan.Zones[scan.Index].Item)) return;
            int index = scan.Index++;
            scan.Done++;
            switch (scan.Group)
            {
                case 0:
                    ReadPlatBuilding(scan, scan.Objects[index]);
                    break;
                case 1:
                    ReadPlatNetwork(scan, scan.Networks[index]);
                    break;
                case 2:
                    var lane = scan.Lanes[index];
                    // Closed banks use a separate, live exclusion mask for their own rails.
                    if(scan.LateRails!=null && scan.LateRails.Contains(lane.Item))break;
                    if (PreparationLive(lane.Item) && EntityManager.HasComponent<Game.Net.UtilityLane>(lane.Item))
                    {
                        Entity lanePrefab = PlatPrefab(lane.Item);
                        if (lanePrefab != Entity.Null && EntityManager.HasComponent<UtilityLaneData>(lanePrefab) &&
                            (EntityManager.GetComponentData<UtilityLaneData>(lanePrefab).m_UtilityTypes & UtilityTypes.Fence) != 0)
                        {
                            if (LandfillCornerFenceHoldSystem.IsOldBorderTwin(EntityManager,lane.Item,scan.Area)) {
                                Mod.log.Info($"PLAT_OLD_BORDER_EXCLUDED area={scan.Area} obsolete={lane.Item}");
                                break;
                            }
                            bool selectedBorder = IsSelectedPlatBorder(scan, lane.Item, lanePrefab) || IsRegradeFence(scan, lane.Item);
#if LANDFILL_PREPARATION_TRIAL
                            selectedBorder = selectedBorder || IsSelectedSeamFence(scan, lane.Item);
#endif
                            bool duplicateBorder = !selectedBorder && IsDuplicatePlatBorder(scan, lane.Item, lanePrefab);
                            if (Mod.DetailedLoggingEnabled)
                            {
                                Entity parent = PlatParent(lane.Item);
                                Mod.log.Info($"PLAT_FENCE site={scan.Site} area={scan.Area} lane={lane.Item} " +
                                    $"prefab={PlatName(lanePrefab)} parent={parent} parentPrefab={PlatName(PlatPrefab(parent))} " +
                                    $"selectedPerimeter={selectedBorder} duplicatePerimeter={duplicateBorder} bounds={lane.Bounds.min}..{lane.Bounds.max}");
                            }
                            if (duplicateBorder)
                            {
                                if (!m_BorderTwins.TryGetValue(scan.Area, out var twins))
                                    m_BorderTwins[scan.Area] = twins = new HashSet<Entity>();
                                twins.Add(lane.Item);
                                break;
                            }
                            if (selectedBorder)
                                AddPlatLane(scan, lane, lanePrefab, PlatKind.SiteFence, PlatClearance.SelectedPerimeter);
                            else
                            {
                                // A standalone fence's edge is its own clearing candidate. Its generated lanes stay with it.
                                Entity laneOwner = PlatOwner(lane.Item);
                                if (!IsStandaloneFenceNetwork(laneOwner, PlatPrefab(laneOwner)))
                                    AddPlatLane(scan, lane, lanePrefab, PlatKind.Fence, ReadPlatProtection(lane.Item));
                            }
                        }
                        else AddPlatLane(scan, lane, lanePrefab, PlatKind.Utility);
                    }
                    else if (PreparationLive(lane.Item) && EntityManager.HasComponent<Game.Net.PedestrianLane>(lane.Item))
                    {
                        Entity owner = PlatOwner(lane.Item);
                        // Standalone lanes and site access can exist without a path edge. Road sidewalks
                        // stay part of their road footprint.
                        if (owner == Entity.Null || owner == scan.Area || EntityManager.HasComponent<Game.Buildings.Building>(owner) ||
                            EntityManager.HasComponent<Surface>(owner) || EntityManager.HasComponent<Space>(owner))
                            AddPlatLane(scan, lane, PlatPrefab(lane.Item), PlatKind.Path, ReadPlatProtection(lane.Item),
                                facilityAccess: owner == scan.Area || owner == scan.Site);
                    }
                    break;
                case 3:
                    ReadPlatArea(scan, scan.Areas[index]);
                    break;
                case 5:
                    AddPlatFeature(scan, PlatKind.Water, scan.Water[index], "Water depth above 0.1 m");
                    break;
            }
        }

        private bool IsRegradeFence(PlatScan scan, Entity lane)
        {
            if (!scan.RegradeCheck || PlatOwner(lane) != scan.Area ||
                !EntityManager.HasBuffer<LandfillCornerFenceHold>(scan.Area)) return false;
            foreach (var hold in EntityManager.GetBuffer<LandfillCornerFenceHold>(scan.Area, true))
                foreach (Entity span in hold.Replacements)
                    if (span == lane) return true;
            return false;
        }

#if LANDFILL_PREPARATION_TRIAL
        private bool IsSelectedSeamFence(PlatScan scan, Entity lane)
        {
            if (!scan.IgnoreSelectedCommittedCover || PlatOwner(lane) != scan.Area ||
                !EntityManager.HasComponent<LandfillTimedFencePiece>(lane) ||
                !EntityManager.HasBuffer<LandfillCornerFenceHold>(scan.Area)) return false;
            foreach (var hold in EntityManager.GetBuffer<LandfillCornerFenceHold>(scan.Area, true))
                foreach (Entity span in hold.Replacements)
                    if (span == lane) return true;
            return false;
        }
#endif

        private bool ReadPlatZoneCell(PlatScan scan, Entity entity)
        {
            if (!PreparationLive(entity) || !EntityManager.HasComponent<ZoneBlock>(entity) || !EntityManager.HasBuffer<ZoneCell>(entity))
            {
                scan.Cell = 0;
                return true;
            }
            var block = EntityManager.GetComponentData<ZoneBlock>(entity);
            var cells = EntityManager.GetBuffer<ZoneCell>(entity, true);
            if (scan.Cell >= cells.Length || block.m_Size.x <= 0)
            {
                scan.Cell = 0;
                return true;
            }
            int index = scan.Cell++;
            if (cells[index].m_Zone.Equals(Game.Zones.ZoneType.None)) return false;
            var cell = new int2(index % block.m_Size.x, index / block.m_Size.x);
            float2 center = ZoneUtils.GetCellPosition(block, cell).xz;
            AddPlatPolygon(scan, PlatKind.Zoning, "Zoned cell", Rectangle(center, block.m_Direction * 4f, MathUtils.Right(block.m_Direction) * 4f));
            return false;
        }

        private Entity PlatPrefab(Entity entity) => EntityManager.HasComponent<PrefabRef>(entity)
            ? EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab : Entity.Null;

        private Entity PlatOwner(Entity entity) => EntityManager.HasComponent<Owner>(entity)
            ? EntityManager.GetComponentData<Owner>(entity).m_Owner : Entity.Null;

        private Entity PlatParent(Entity entity)
        {
            Entity owner = PlatOwner(entity);
            if (owner != Entity.Null) return owner;
            return EntityManager.HasComponent<Game.Objects.Attached>(entity)
                ? EntityManager.GetComponentData<Game.Objects.Attached>(entity).m_Parent : Entity.Null;
        }

        private bool IsSelectedPlatAsset(PlatScan scan, Entity entity)
        {
            for (int depth = 0; depth < 16 && entity != Entity.Null; depth++, entity = PlatParent(entity))
                if (entity == scan.Site || entity == scan.Area || scan.SiteExtensions.Contains(entity)) return true;
            return false;
        }

        private PlatClearance ReadPlatProtection(Entity entity)
        {
            Entity parent = PlatParent(entity);
            for (int depth = 0; depth < 16 && parent != Entity.Null; depth++, parent = PlatParent(parent))
                if (EntityManager.HasComponent<Game.Buildings.Building>(parent) || IsPlatBuildingExtension(parent, PlatPrefab(parent)))
                    return PlatClearance.BuildingOwned;
            return PlatClearance.Protected;
        }

        private bool IsStandalonePlatAsset(Entity entity) => entity != Entity.Null &&
            !EntityManager.HasComponent<Owner>(entity) && !EntityManager.HasComponent<Game.Objects.Attached>(entity) &&
            !EntityManager.HasComponent<Native>(entity);

        private bool IsStandaloneFenceNetwork(Entity entity, Entity prefab) => IsStandalonePlatAsset(entity) &&
            EntityManager.HasComponent<Edge>(entity) && EntityManager.HasComponent<NetFenceData>(prefab);

        private bool IsSelectedPlatBorder(PlatScan scan, Entity lane, Entity prefab)
        {
            if (PlatOwner(lane) != scan.Area || !EntityManager.HasComponent<AreaLane>(lane) ||
                !EntityManager.HasComponent<Game.Net.SecondaryLane>(lane) || !EntityManager.HasComponent<Curve>(lane) ||
                EntityManager.HasComponent<Game.Net.ConnectionLane>(lane) || EntityManager.HasComponent<Game.Objects.Attached>(lane) ||
                EntityManager.GetComponentData<UtilityLaneData>(prefab).m_UtilityTypes != UtilityTypes.Fence)
                return false;
            Entity areaPrefab = PlatPrefab(scan.Area);
            return EntityManager.HasComponent<EnclosedAreaData>(areaPrefab) &&
                EntityManager.GetComponentData<EnclosedAreaData>(areaPrefab).m_BorderLanePrefab == prefab;
        }

        private bool IsDuplicatePlatBorder(PlatScan scan, Entity lane, Entity prefab)
        {
            if (PlatParent(lane) != scan.Area || EntityManager.HasComponent<Game.Net.ConnectionLane>(lane) ||
                !EntityManager.HasComponent<Curve>(lane) || !EntityManager.HasBuffer<Game.Net.SubLane>(scan.Area))
                return false;

            var footprint = EntityManager.GetComponentData<Curve>(lane).m_Bezier;
            // Count the stock span once in the survey. Leave both game entities alone.
            foreach (var reference in EntityManager.GetBuffer<Game.Net.SubLane>(scan.Area, true))
            {
                Entity stock = reference.m_SubLane;
                if (stock != lane && PreparationLive(stock) && PlatPrefab(stock) == prefab &&
                    IsSelectedPlatBorder(scan, stock, prefab) &&
                    LandfillCornerFenceHold.SameFootprint(footprint, EntityManager.GetComponentData<Curve>(stock).m_Bezier))
                    return true;
            }
            return false;
        }

        private bool IsPlatGarbageFacility(Entity entity, Entity prefab) =>
            EntityManager.HasComponent<Game.Buildings.GarbageFacility>(entity) || EntityManager.HasComponent<GarbageFacilityData>(prefab);

        private bool IsPlatBuildingExtension(Entity entity, Entity prefab) =>
            EntityManager.HasComponent<Game.Buildings.Extension>(entity) || EntityManager.HasComponent<Game.Buildings.ServiceUpgrade>(entity) ||
            EntityManager.HasComponent<BuildingExtensionData>(prefab);

        private void ReadPlatBuilding(PlatScan scan, PreparationHit<Entity> building)
        {
            Entity entity = building.Item;
            if (!PreparationLive(entity)) return;
            if ((entity == scan.Site || scan.SiteExtensions.Contains(entity)) &&
                EntityManager.HasComponent<Game.Objects.Transform>(entity)) return;
            Entity prefab = PlatPrefab(entity);
            bool extension = IsPlatBuildingExtension(entity, prefab);
            if (!extension && !EntityManager.HasComponent<Game.Buildings.Building>(entity)) return;
            bool selectedAsset = IsSelectedPlatAsset(scan, entity);
            if (selectedAsset && entity != scan.Site && prefab != Entity.Null && prefab == PlatPrefab(scan.Site)) return;
            PlatKind kind = entity == scan.Site ? PlatKind.LandfillBuilding :
                selectedAsset ? (extension ? PlatKind.LandfillExtension : PlatKind.Building) :
                IsPlatGarbageFacility(entity, prefab) ? PlatKind.GarbageFacility :
                EntityManager.HasComponent<ParkData>(prefab) ? PlatKind.Park :
                extension || EntityManager.HasComponent<ServiceObjectData>(prefab) ? PlatKind.Service :
                EntityManager.HasComponent<SpawnableBuildingData>(prefab) ? PlatKind.ZonedBuilding : PlatKind.Building;
            AddPlatBuilding(scan, entity, prefab, kind, building.Bounds);
        }

        private void ReadPlatNetwork(PlatScan scan, PreparationHit<Entity> hit)
        {
            Entity entity = hit.Item;
            if (!PreparationLive(entity)) return;
            Entity prefab = PlatPrefab(entity);
            string name = PlatName(prefab);
            bool fence = EntityManager.HasComponent<NetFenceData>(prefab);
            bool path = EntityManager.HasComponent<PathwayData>(prefab) ||
                name.IndexOf(" Path", StringComparison.OrdinalIgnoreCase) >= 0;
            PlatKind kind = fence ? PlatKind.Fence :
                path ? PlatKind.Path : EntityManager.HasComponent<Road>(entity) ? PlatKind.Road : PlatKind.Network;
            PlatClearance clearance = fence || path ? ReadPlatProtection(entity) : PlatClearance.Protected;
            if (fence && IsStandaloneFenceNetwork(entity, prefab))
            {
                kind = PlatKind.StandaloneFence;
                clearance = PlatClearance.StandaloneFence;
            }
            else if (path && EntityManager.HasComponent<Edge>(entity) && EntityManager.HasComponent<PathwayData>(prefab) && IsStandalonePlatAsset(entity))
                clearance = PlatClearance.StandalonePath;
            if (EntityManager.HasComponent<Game.Net.Node>(entity))
            {
                // Connecting lanes/edges identify junctions when the node itself has a generic prefab.
                if (kind == PlatKind.Network && EntityManager.HasBuffer<ConnectedEdge>(entity))
                    foreach (var connection in EntityManager.GetBuffer<ConnectedEdge>(entity, true))
                    {
                        if (!PreparationLive(connection.m_Edge)) continue;
                        Entity edgePrefab = PlatPrefab(connection.m_Edge);
                        if (EntityManager.HasComponent<PathwayData>(edgePrefab)) kind = PlatKind.Path;
                        if (!EntityManager.HasComponent<Road>(connection.m_Edge)) continue;
                        kind = PlatKind.Road;
                        break;
                    }
                if ((kind == PlatKind.Road || kind == PlatKind.Path) && EntityManager.HasComponent<NodeGeometry>(entity))
                {
                    var bounds = EntityManager.GetComponentData<NodeGeometry>(entity).m_Bounds.xz;
                    var footprint = kind == PlatKind.Path ? ReadPathJunctionFootprint(entity, bounds) : null;
                    if (footprint != null) AddPlatPolygon(scan, kind, "Path junction", footprint, clearance);
                    else AddPlatFeature(scan, kind, bounds, kind == PlatKind.Road ? "Road junction" : "Path junction", clearance: clearance);
                }
            }
            else if (EntityManager.HasComponent<EdgeGeometry>(entity))
            {
                var geometry = EntityManager.GetComponentData<EdgeGeometry>(entity);
                int firstSegment = scan.Features.Count;
                AddPlatNetworkSegment(scan, kind, geometry.m_Start, name, clearance);
                AddPlatNetworkSegment(scan, kind, geometry.m_End, name, clearance);
                for(int i=firstSegment;i<scan.Features.Count;i++)
                {
                    var part = scan.Features[i]; part.Source = entity; scan.Features[i] = part;
                }
            }
            else if (kind == PlatKind.Network && EntityManager.HasComponent<Curve>(entity) &&
                EntityManager.HasComponent<NetGeometryData>(prefab))
            {
                var curve = EntityManager.GetComponentData<Curve>(entity);
                float width = EntityManager.GetComponentData<NetGeometryData>(prefab).m_DefaultWidth;
                if (width > 0f) AddPlatNetworkCurve(scan, kind, curve, width, name, clearance);
                else AddPlatFeature(scan, kind, hit.Bounds, name, clearance: clearance);
            }
            else AddPlatFeature(scan, kind, hit.Bounds, name, clearance: clearance);
        }

        private float2[] ReadPathJunctionFootprint(Entity node, Bounds2 bounds)
        {
            if (!EntityManager.HasBuffer<ConnectedEdge>(node)) return null;
            float2 center = (bounds.min + bounds.max) * .5f;
            var points = new List<float2> { center };
            foreach (var connection in EntityManager.GetBuffer<ConnectedEdge>(node, true))
            {
                Entity edge = connection.m_Edge;
                if (!PreparationLive(edge) || !EntityManager.HasComponent<EdgeGeometry>(edge) ||
                    !EntityManager.HasComponent<PathwayData>(PlatPrefab(edge))) return null;
                var geometry = EntityManager.GetComponentData<EdgeGeometry>(edge);
                var first = geometry.m_Start;
                var last = geometry.m_End;
                AddCap(first.m_Left.a.xz, first.m_Right.a.xz, last.m_Left.d.xz, last.m_Right.d.xz);
            }
            var ordered = points.Distinct().OrderBy(point => point.x).ThenBy(point => point.y).ToArray();
            if (ordered.Length < 3) return null;
            var hull = new List<float2>();
            foreach (var point in ordered) AddPoint(point, 0);
            int upper = hull.Count - 1;
            for (int index = ordered.Length - 2; index >= 0; index--) AddPoint(ordered[index], upper);
            hull.RemoveAt(hull.Count - 1);
            return hull.Count >= 3 ? hull.ToArray() : null;

            void AddCap(float2 firstLeft, float2 firstRight, float2 lastLeft, float2 lastRight)
            {
                bool first = math.distancesq(center, (firstLeft + firstRight) * .5f) <=
                    math.distancesq(center, (lastLeft + lastRight) * .5f);
                float2 left = first ? firstLeft : lastLeft, right = first ? firstRight : lastRight;
                if (math.all(math.isfinite(left)) && math.all(math.isfinite(right)))
                {
                    points.Add(left);
                    points.Add(right);
                }
            }

            void AddPoint(float2 point, int start)
            {
                while (hull.Count > start + 1 &&
                    CrossGradeVectors(hull[hull.Count - 1] - hull[hull.Count - 2], point - hull[hull.Count - 1]) <= .001f)
                    hull.RemoveAt(hull.Count - 1);
                hull.Add(point);
            }
        }

        private void ReadPlatArea(PlatScan scan, PreparationHit<AreaSearchItem> hit)
        {
            Entity area = hit.Item.m_Area;
            if (area == scan.Area || !PreparationLive(area)) return;
            if(scan.LateRails!=null&&EntityManager.HasComponent<LandfillTestCover>(area)){
                var cap=EntityManager.GetComponentData<LandfillTestCover>(area);
                if(cap.Facility==scan.Site&&cap.Source==scan.Area)return;
            }
            if ((scan.RegradeCheck||scan.LateRails!=null) && EntityManager.HasComponent<LandfillExteriorCover>(area) &&
                EntityManager.GetComponentData<LandfillExteriorCover>(area).Facility == scan.Site &&
                !EntityManager.HasComponent<Owner>(area) && !EntityManager.HasComponent<Storage>(area)) return;
#if LANDFILL_PREPARATION_TRIAL
            if (scan.IgnoreSelectedCommittedCover && EntityManager.HasComponent<LandfillTestCover>(area))
            {
                var cover = EntityManager.GetComponentData<LandfillTestCover>(area);
                if (cover.Facility == scan.Site && cover.Source == scan.Area) return;
            }
#endif
            Entity prefab = PlatPrefab(area);
            string name = PlatName(prefab);
            PlatKind kind;
            PlatClearance clearance = PlatClearance.Protected;
            if (EntityManager.HasComponent<Surface>(area) || EntityManager.HasComponent<SurfaceData>(prefab))
            {
                var layer = EntityManager.HasComponent<SurfaceLayerData>(area)
                    ? EntityManager.GetComponentData<SurfaceLayerData>(area).m_Layer : SurfaceLayer.None;
                if (layer == SurfaceLayer.Below && !scan.ProtectBelowSurfaces) return;
                kind = layer == SurfaceLayer.Above ? PlatKind.SurfaceAbove : PlatKind.SurfaceUnspecified;
                if(!scan.SurfaceChecks.TryGetValue(area,out clearance))
                {
                    clearance = layer!=SurfaceLayer.Below && EntityManager.HasBuffer<Game.Areas.Node>(area) &&
                        (IsStandalonePlatAsset(area) && m_Surface.SurfaceRemovalBlock(area)==null ||
                         name=="Agriculture Surface 01" && SafeFarm(area))
                        ? PlatClearance.StandaloneSurface : ReadPlatProtection(area);
                    scan.SurfaceChecks[area]=clearance;
                }
            }
            else if (EntityManager.HasComponent<MapTile>(area))
            {
                if (!EntityManager.HasComponent<Native>(area) ||
                    World.GetOrCreateSystemManaged<Game.City.CityConfigurationSystem>().unlockMapTiles) return;
                kind = PlatKind.Tile;
                name = "Unpurchased tile";
            }
            else
            {
                bool lot = EntityManager.HasComponent<Lot>(area) || EntityManager.HasComponent<Storage>(area);
                bool space = EntityManager.HasComponent<Space>(area) || EntityManager.HasComponent<Game.Areas.Terrain>(area);
                if (!lot && !space) return;
                Entity owner = PlatOwner(area);
                Entity ownerPrefab = PlatPrefab(owner);
                // Keep owned lot constraints without classifying their triangles as a second facility.
                kind = IsSelectedPlatAsset(scan, area) ? (space ? PlatKind.Space : PlatKind.Parcel) :
                    EntityManager.HasComponent<ParkData>(ownerPrefab) || EntityManager.HasComponent<ParkData>(prefab)
                    ? PlatKind.Park : IsPlatGarbageFacility(owner, ownerPrefab) && owner != scan.Site
                        ? PlatKind.GarbageFacility : space ? PlatKind.Space : PlatKind.Parcel;
            }
            AddPlatFeature(scan, kind, hit.Bounds, name, ReadPlatTriangle(area, hit.Item.m_Triangle), clearance, source:area);
        }

        private string PlatName(Entity entity) => entity != Entity.Null &&
            World.GetOrCreateSystemManaged<PrefabSystem>().TryGetPrefab<PrefabBase>(entity, out var prefab) ? prefab.name : "";

        private void AddPlatSiteBuilding(PlatScan scan, Entity building, PlatKind kind)
        {
            if (!EntityManager.HasComponent<Game.Objects.Transform>(building)) return;
            var transform = EntityManager.GetComponentData<Game.Objects.Transform>(building);
            var prefab = PlatPrefab(building);
            var bounds = EntityManager.HasComponent<ObjectGeometryData>(prefab)
                ? Game.Objects.ObjectUtils.CalculateBounds(transform.m_Position, transform.m_Rotation,
                    EntityManager.GetComponentData<ObjectGeometryData>(prefab)).xz
                : new Bounds2(transform.m_Position.xz, transform.m_Position.xz);
            AddPlatBuilding(scan, building, prefab, kind, bounds);
        }

        private void AddPlatBuilding(PlatScan scan, Entity building, Entity prefab, PlatKind kind, Bounds2 fallback)
        {
            string name = PlatName(prefab);
            int2 lot = default;
            if (prefab != Entity.Null && EntityManager.HasComponent<BuildingExtensionData>(prefab))
                lot = EntityManager.GetComponentData<BuildingExtensionData>(prefab).m_LotSize;
            else if (prefab != Entity.Null && EntityManager.HasComponent<BuildingData>(prefab))
                lot = EntityManager.GetComponentData<BuildingData>(prefab).m_LotSize;
            if (math.cmin(lot) <= 0 || !EntityManager.HasComponent<Game.Objects.Transform>(building))
            {
                AddPlatFeature(scan, kind, ExpandPreparationBounds(fallback, 2f), name);
                return;
            }
            var transform = EntityManager.GetComponentData<Game.Objects.Transform>(building);
            float2 x = math.mul(transform.m_Rotation, new float3(lot.x * 4f, 0f, 0f)).xz;
            float2 z = math.mul(transform.m_Rotation, new float3(0f, 0f, lot.y * 4f)).xz;
            bool externalLot = !EntityManager.HasComponent<BuildingExtensionData>(prefab) ||
                EntityManager.GetComponentData<BuildingExtensionData>(prefab).m_External;
            float terrainBlendWidth = externalLot && EntityManager.HasComponent<ObjectGeometryData>(prefab) ?
                Game.Objects.ObjectUtils.GetTerrainSmoothingWidth((float2)lot * 8f) : 0f;
            AddPlatPolygon(scan, kind, name, Rectangle(transform.m_Position.xz, x, z), terrainBlendWidth: terrainBlendWidth);
        }

        private void AddPlatLane(PlatScan scan, PreparationHit<Entity> lane, Entity prefab, PlatKind kind,
            PlatClearance clearance = PlatClearance.Protected, bool facilityAccess = false)
        {
            string name = PlatName(prefab);
            if (!EntityManager.HasComponent<Curve>(lane.Item))
            {
                AddPlatFeature(scan, kind, ExpandPreparationBounds(lane.Bounds, .35f), name,
                    clearance: clearance, facilityAccess: facilityAccess);
                return;
            }
            var curve = EntityManager.GetComponentData<Curve>(lane.Item);
            float halfWidth = prefab != Entity.Null && EntityManager.HasComponent<NetLaneData>(prefab)
                ? math.max(.25f, EntityManager.GetComponentData<NetLaneData>(prefab).m_Width * .5f) : .4f;
            int pieces = math.clamp((int)math.ceil(curve.m_Length / 8f), 1, 32);
            float2 start = curve.m_Bezier.a.xz;
            for (int i = 1; i <= pieces; i++)
            {
                float2 end = MathUtils.Position(curve.m_Bezier, i / (float)pieces).xz;
                float2 delta = end - start;
                if (math.lengthsq(delta) > .0001f)
                    AddPlatPolygon(scan, kind, name, Rectangle((start + end) * .5f, delta * .5f,
                        math.normalize(MathUtils.Right(delta)) * halfWidth), clearance, facilityAccess: facilityAccess);
                start = end;
            }
        }

        private static float2[] Rectangle(float2 center, float2 x, float2 z) =>
            new[] { center - x - z, center + x - z, center + x + z, center - x + z };

        private static void AddPlatPolygon(PlatScan scan, PlatKind kind, string name, float2[] polygon,
            PlatClearance clearance = PlatClearance.Protected, float terrainBlendWidth = 0f, bool facilityAccess = false)
        {
            var bounds = new Bounds2(polygon[0], polygon[0]);
            foreach (var point in polygon)
            {
                bounds.min = math.min(bounds.min, point);
                bounds.max = math.max(bounds.max, point);
            }
            AddPlatFeature(scan, kind, bounds, name, polygon, clearance, terrainBlendWidth, facilityAccess);
        }

        private static void AddPlatNetworkSegment(PlatScan scan, PlatKind kind, Segment segment, string name, PlatClearance clearance)
        {
            int pieces = math.clamp((int)math.ceil(segment.middleLength / 8f), 1, 40);
            float2 left = segment.m_Left.a.xz, right = segment.m_Right.a.xz;
            for (int i = 1; i <= pieces; i++)
            {
                float t = i / (float)pieces;
                float2 nextLeft = MathUtils.Position(segment.m_Left, t).xz, nextRight = MathUtils.Position(segment.m_Right, t).xz;
                AddPlatPolygon(scan, kind, name, new[] { left, right, nextRight, nextLeft }, clearance);
                left = nextLeft;
                right = nextRight;
            }
        }

        private static void AddPlatNetworkCurve(PlatScan scan, PlatKind kind, Curve curve, float width,
            string name, PlatClearance clearance)
        {
            int pieces = math.clamp((int)math.ceil(curve.m_Length / 8f), 1, 80);
            float2 previousPoint = curve.m_Bezier.a.xz;
            float2 previousOffset = SideOffset(0f);
            for (int i = 1; i <= pieces; i++)
            {
                float time = i / (float)pieces;
                float2 point = MathUtils.Position(curve.m_Bezier, time).xz;
                float2 offset = SideOffset(time);
                AddPlatPolygon(scan, kind, name, new[] { previousPoint - previousOffset, previousPoint + previousOffset,
                    point + offset, point - offset }, clearance);
                previousPoint = point;
                previousOffset = offset;
            }

            float2 SideOffset(float time)
            {
                float2 tangent = math.normalizesafe(MathUtils.Tangent(curve.m_Bezier, time).xz,
                    math.normalizesafe(curve.m_Bezier.d.xz - curve.m_Bezier.a.xz));
                return new float2(-tangent.y, tangent.x) * (width * .5f);
            }
        }

        private float2[] ReadPlatTriangle(Entity area, int triangle)
        {
            if (!EntityManager.HasBuffer<Triangle>(area) || !EntityManager.HasBuffer<Game.Areas.Node>(area)) return null;
            var triangles = EntityManager.GetBuffer<Triangle>(area, true);
            if (triangle < 0 || triangle >= triangles.Length) return null;
            int3 ids = triangles[triangle].m_Indices;
            var nodes = EntityManager.GetBuffer<Game.Areas.Node>(area, true);
            if (math.cmin(ids) < 0 || math.cmax(ids) >= nodes.Length) return null;
            return new[] { nodes[ids.x].m_Position.xz, nodes[ids.y].m_Position.xz, nodes[ids.z].m_Position.xz };
        }

        private static void AddPlatFeature(PlatScan scan, PlatKind kind, Bounds2 bounds, string name, float2[] polygon = null,
            PlatClearance clearance = PlatClearance.Protected, float terrainBlendWidth = 0f, bool facilityAccess = false, Entity source = default)
        {
            if (!math.all(math.isfinite(bounds.min)) || !math.all(math.isfinite(bounds.max)) || !MathUtils.Intersect(scan.Bounds, bounds)) return;
            if (scan.Features.Count >= PlatHitLimit) throw new InvalidOperationException("Too many constraint footprints for this preview.");
            scan.Features.Add(new PlatFeature { Kind = kind, Bounds = new Bounds2(math.max(bounds.min, scan.Bounds.min),
                math.min(bounds.max, scan.Bounds.max)), Name = name, Polygon = polygon, Clearance = clearance,
                TerrainBlendWidth = terrainBlendWidth, FacilityAccess = facilityAccess, Source = source });
        }

        private static List<int> FacilityFrontageEdges(float2[] outline, List<PlatFeature> features)
        {
            var result = new List<int>();
            if (outline == null) return result;
            var facility = features.FindAll(feature => feature.Kind == PlatKind.LandfillBuilding || feature.FacilityAccess);
            for (int edge = 0; edge < outline.Length; edge++)
            {
                float2 start = outline[edge], end = outline[(edge + 1) % outline.Length];
                float length = math.distance(start, end);
                if (length < .1f) continue;
                float2 along = (end - start) / length;
                // A shared endpoint next to the building is not a second frontage.
                // Actual footprints, access paths, corners and fence returns still undergo collision checks.
                float halfLength = length * .5f - math.min(12f, length * .25f);
                foreach (var feature in facility)
                {
                    if (!PlatStripIntersects(feature, (start + end) * .5f, along, new float2(-along.y, along.x), halfLength, 8f))
                        continue;
                    result.Add(edge);
                    break;
                }
            }
            return result;
        }

        private static string FrontageGradeIssue(LandfillPreparationDraft draft, float2[] outline, List<PlatFeature> features)
        {
            foreach (int edge in FacilityFrontageEdges(outline, features))
                if (edge * 3 < draft.Choices.Length && (draft.Choices[edge * 3] == 2 || draft.Choices[edge * 3] == 4))
                    return $"Edge {edge + 1} serves the main landfill building or its access. Choose an inward grade or keep it as is.";
            return "";
        }

        internal string CurrentFrontageGradeIssue(Entity site, LandfillPreparationDraft draft)
        {
            if (!CurrentOutwardSurvey(site, draft)) return "";
            return FrontageGradeIssue(draft, ReadGradingFootprint(EntityManager.GetBuffer<LandfillPreparationOutline>(site, true)), m_OutwardSurveyFeatures);
        }

        private static string EncodePlatSurvey(PlatScan scan, out uint2 obstacleStamp)
        {
            var bounds = scan.Bounds;
            var output = new StringBuilder(FormattableString.Invariant(
                $"{{\"bounds\":[{bounds.min.x:R},{bounds.min.y:R},{bounds.max.x:R},{bounds.max.y:R}],\"features\":["));
            var unique = new HashSet<string>(StringComparer.Ordinal);
            foreach (var f in scan.Features)
            {
                var name = Uri.EscapeDataString(f.Name ?? "");
                var itemBuilder = new StringBuilder(FormattableString.Invariant($"[{(int)f.Kind},{f.Bounds.min.x:R},{f.Bounds.min.y:R},{f.Bounds.max.x:R},{f.Bounds.max.y:R},\"{name}\""));
                if (f.Polygon != null)
                {
                    itemBuilder.Append(",[");
                    for (int i = 0; i < f.Polygon.Length; i++)
                    {
                        if (i != 0) itemBuilder.Append(',');
                        var point = f.Polygon[i];
                        itemBuilder.Append(FormattableString.Invariant($"[{point.x:R},{point.y:R}]"));
                    }
                    itemBuilder.Append(']');
                }
                if (f.Clearance != PlatClearance.Protected || f.TerrainBlendWidth > 0f)
                {
                    if (f.Polygon == null) itemBuilder.Append(",null");
                    itemBuilder.Append(',').Append((int)f.Clearance);
                }
                if (f.TerrainBlendWidth > 0f)
                    itemBuilder.Append(FormattableString.Invariant($",{f.TerrainBlendWidth:R}"));
                string item = itemBuilder.Append(']').ToString();
                if (!unique.Add(item)) continue;
                if (unique.Count > 1) output.Append(',');
                // Runtime IDs identify individual decorations for review only. Keep them out of the geometry hash.
                if(f.Kind==PlatKind.SurfaceUnspecified && f.Name=="Agriculture Surface 01" && f.Source!=Entity.Null)
                {
                    output.Append(item,0,item.Length-1);
                    if(f.Clearance==PlatClearance.Protected && f.TerrainBlendWidth<=0f)
                        output.Append(f.Polygon==null ? ",null,0" : ",0");
                    if(f.TerrainBlendWidth<=0f) output.Append(",0");
                    output.Append($",\"{f.Source.Index}:{f.Source.Version}\"]");
                }
                else output.Append(item);
            }
            var frontage = FacilityFrontageEdges(scan.GradeTerrain?.Outline ?? scan.ReviewOutline, scan.Features);
            string frontageText = string.Join(",", frontage);
            // Bump when the grading rules change. A matching site alone cannot validate older cut/fill cells.
            const string gradingRules = "513-shallow-first-15";
            obstacleStamp = RecommendationHash(FormattableString.Invariant(
                $"{gradingRules};{bounds.min.x:R},{bounds.min.y:R},{bounds.max.x:R},{bounds.max.y:R};{frontageText}"));
            foreach (string footprint in unique.OrderBy(item => item, StringComparer.Ordinal))
                obstacleStamp = RecommendationHash(footprint, obstacleStamp);
            return output.Append("],\"frontageEdges\":[").Append(frontageText).Append("]}").ToString();
        }
    }
}
