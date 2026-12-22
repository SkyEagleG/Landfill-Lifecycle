#if LANDFILL_PREPARATION_TRIAL
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Game.Areas;
using Game.Common;
using Game.Prefabs;
using Game.Rendering;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    public sealed partial class LandfillPreparationTrial
    {
        private bool m_RatioSiteInventory, m_RatioSecondSite, m_RatioSiteCreate;
        private bool m_SingleMoundTrial;
        private bool m_CornerTrial;
        private bool m_AdjacentCornerTrial;
        private bool m_PerimeterCornerTrial;
        private bool m_PerimeterPadTrial;
        private string m_SingleMoundLayout;

        internal bool UsesFirstCornerTrial(Entity site) => m_CornerTrial && UsesTimedButton(site);
        internal bool UsesPerimeterCornerTrial(Entity site) => m_PerimeterCornerTrial && UsesTimedButton(site);
        internal bool AllowsPartialPerimeterTrial(Entity site) => UsesPerimeterCornerTrial(site) && !FullCornerCapacity;
        internal bool UsesPerimeterPadTrial(Entity site) => m_PerimeterPadTrial && UsesTimedButton(site);
        private bool m_SecondSiteDraftQueued, m_SecondSiteBeginRequested;
        private bool m_PlayerOutwardHandoff;
        private DateTime m_LastPlayerOutwardPoll;
        private HashSet<Entity> m_OriginalTrialSites;

        internal bool TestsMoundTerrainBlend(Entity site)
        {
            if (!m_RatioSecondSite || !m_TimedRatioFixture || !UsesTimedButton(site) || !m_SecondSiteDraftQueued)
                return false;
            string marker = Output("test-mound-terrain-blend.txt");
            return File.Exists(marker) && string.Equals(File.ReadAllText(marker).Trim(),
                m_Preparation.ReadGradingDraft(site), StringComparison.Ordinal);
        }

        private void FocusSecondSitePlacement()
        {
            string path = Output("placement-focus-xz.txt");
            if (!File.Exists(path)) return;
            float2 point = ReadSecondSitePosition(path);
            var camera = World.GetExistingSystemManaged<CameraUpdateSystem>()?.gamePlayController;
            var terrain = World.GetExistingSystemManaged<TerrainSystem>().GetHeightData(waitForPending: true);
            if (camera == null || !terrain.isCreated) return;
            float height = TerrainUtils.SampleHeight(ref terrain, AtPhysicalPoint(point));
            camera.pivot = new UnityEngine.Vector3(point.x, height, point.y);
            camera.rotation = new UnityEngine.Vector3(80f, 0f, 0f);
            camera.zoom = 310f;
        }

        private void ExportSecondSiteSurvey()
        {
            if (m_PlayerOutwardSmoke && m_SecondSiteBeginRequested)
            {
                DateTime now = DateTime.UtcNow;
                if (m_LastPlayerOutwardPoll != default && now - m_LastPlayerOutwardPoll > TimeSpan.FromSeconds(30))
                    m_Deadline += now - m_LastPlayerOutwardPoll;
                m_LastPlayerOutwardPoll = now;
                var cover = World.GetExistingSystemManaged<LandfillSurfacePrototype>();
                var closure = World.GetExistingSystemManaged<LandfillClosureSystem>();
                if (m_PlayerOutwardHandoff) TracePlayerOutwardAccessLane();
                if (!m_PlayerOutwardHandoff && cover.HasCappingPlan(m_Facility))
                {
                    VerifyPlayerOutwardReadback(finished: false);
                    Log($"PLAYER_OUTWARD_CAPPING_HANDOFF {cover.MaterialsEstimate(m_Facility)}");
                    m_PlayerOutwardHandoff = true;
                    m_Deadline = DateTime.UtcNow.AddMinutes(5);
                }
                else if (m_PlayerOutwardHandoff && closure.GetPhase(m_Facility) == LandfillLifecyclePhase.Closed)
                {
                    VerifyPlayerOutwardReadback(finished: true);
                    if (File.Exists(Output("save-player-outward.txt")))
                    {
                        m_Simulation.selectedSpeed = 0f;
                        m_SavingFinishedCornerCap = true;
                        m_CornerAssetCleanup = UnityEngine.Resources.UnloadUnusedAssets();
                        m_Deadline = DateTime.UtcNow.AddSeconds(90);
                        m_Step = Step.CornerPlacementSaveReady;
                    }
                    else Finish("PLAYER_OUTWARD_CAPPING_CLOSED");
                }
                else if (m_PlayerOutwardHandoff && cover.CappingPropDecision(m_Facility).Length != 0)
                    cover.ChooseCappingProps(m_Facility, 2);
                else
                {
                    string result = World.GetExistingSystemManaged<LandfillPlayerOutwardConstruction>().Status(m_Facility);
                    if (DateTime.UtcNow >= m_Deadline || result.StartsWith("Outward Pre-capping stopped.", StringComparison.Ordinal))
                    {
                        Log($"PLAYER_OUTWARD_SMOKE_STOPPED {result} capping={cover.CappingStatus(m_Facility)}");
                        Finish("PLAYER_OUTWARD_SMOKE_STOPPED");
                    }
                }
                return;
            }
            if (!string.IsNullOrEmpty(m_AutomaticOutwardSaveFailure))
            {
                Log($"AUTOMATIC_OUTWARD_APPROVAL_FAILED {m_AutomaticOutwardSaveFailure}");
                Finish("AUTOMATIC_OUTWARD_APPROVAL_REJECTED");
                return;
            }
            if (m_Preparation.PlatSurveyProgress > 0) return;
            if (BuildingBlendTrialRequested())
            {
                StartBuildingBlendTrial();
                return;
            }
            string draft = m_Preparation.ReadGradingDraft(m_Facility);
            string terrain = m_Preparation.ReadGradingTerrain(m_Facility, draft);
            if (terrain.Length == 0) return;
            if (!File.Exists(Output("second-site-terrain.json")))
            {
                File.WriteAllText(Output("second-site-terrain.json"), terrain);
                File.WriteAllText(Output("second-site-profiles.json"), m_Preparation.ReadGradingProfiles(m_Facility));
                File.WriteAllText(Output("second-site-obstacles.json"), m_Preparation.ReadPlatSurvey(m_Facility, draft));
                if (m_SingleMoundTrial)
                {
                    File.WriteAllText(Output("survey-draft.txt"), draft);
                    if (m_PerimeterCornerTrial)
                        File.WriteAllLines(Output("protected-survey.txt"), ReadTimedProtected());
                    if (HasPerimeterGroundReservation())
                        ExportPerimeterGroundGrid();
                    var outline = EntityManager.GetBuffer<LandfillPreparationOutline>(m_Facility, true);
                    File.WriteAllLines(Output("survey-outline.txt"), outline.AsNativeArray().ToArray()
                        .Select(node => FormattableString.Invariant($"{node.Position.x:R},{node.Position.z:R}")));
                }
            }
            string beginPath = Output("second-site-begin-request.txt");
            if (File.Exists(Output("corner-plateau-survey-only.txt")))
            {
                ExportCornerPlateauSurvey();
                return;
            }
            if (!m_SecondSiteBeginRequested && m_SecondSiteDraftQueued &&
                LandfillPreparationSystem.IsApprovedGradingDraft(draft) && File.Exists(beginPath) &&
                string.Equals(draft, File.ReadAllText(beginPath).Trim(), StringComparison.Ordinal))
            {
                m_SecondSiteBeginRequested = true;
                World.GetExistingSystemManaged<ToolSystem>().selected = m_Facility;
                World.GetExistingSystemManaged<LandfillLifecycleUISystem>().BeginPreCapping();
                if (m_PlayerOutwardSmoke)
                {
                    FocusSecondSitePlacement();
                    m_Deadline = DateTime.UtcNow.AddMinutes(2);
                    m_LastPlayerOutwardPoll = DateTime.UtcNow;
                    m_Simulation.selectedSpeed = 3f;
                }
                Log($"SECOND_SITE_BEGIN_REQUEST facility={m_Facility}");
                return;
            }
            if (m_SecondSiteDraftQueued || m_Preparation.HasGradingDraft(m_Facility) ||
                !File.Exists(Output("second-site-draft-request.txt"))) return;
            string request = File.ReadAllText(Output("second-site-draft-request.txt")).Trim();
            Require(m_Preparation.TryPrepareGradingDraft(m_Facility, request, out var plan, out var mounds, out string error), error);
            if (IsMixedCornerTrial)
            {
                Require(IsMixedCornerDraft(plan) && mounds.Length == MixedMoundCount && !request.Contains("~"),
                    "The mixed fixture needs the approved Edge 2, Edge 3 and central receiver choices.");
                Log($"MIXED_DRAFT_FITTED interiorDonor={IsInteriorDonorTrial} hybrid={IsMixedHybridTrial} mounds={mounds.Length}");
            }
            else if (m_PerimeterCornerTrial)
            {
                Require(IsWholeInwardPerimeter(plan) && !request.Contains("~"),
                    "The perimeter preview requires a whole inward grade on every edge.");
                Log($"PERIMETER_DRAFT_FITTED edges={plan.Choices.Length / 3} mounds={mounds.Length}");
            }
            else if (m_AdjacentCornerTrial)
            {
                Require(TryReadAdjacentInwardEdges(plan, out int first, out int second) && !request.Contains("~"),
                    "The adjacent-corner preview needs exactly two inward plans that meet at their shared landfill area node.");
                Log($"ADJACENT_CORNER_DRAFT firstEdge={first + 1} secondEdge={second + 1} mounds={mounds.Length}");
            }
            else if (m_CornerTrial)
            {
                Require(mounds.Length > 0 && !request.Contains("~") &&
                    Enumerable.Range(0, plan.Choices.Length / 3).Count(edge => plan.Choices[edge * 3] != 0) == 1 &&
                    plan.Choices[mounds[0].Edge * 3] == 3 && plan.Choices[mounds[0].Edge * 3 + 2] / 6 == 0,
                    "The corner preview requires one whole inward edge with fitted receiving mounds.");
                Log($"CORNER_DRAFT_FITTED edge={mounds[0].Edge + 1} mounds={mounds.Length}");
            }
            else if (m_SingleMoundTrial)
            {
                string layout = File.ReadAllText(Output("single-mound-layout.txt")).Trim();
                Require((layout == "Center" || layout == "Crest") && mounds.Length == 1 &&
                    Enumerable.Range(0, plan.Choices.Length / 3).Count(edge => plan.Choices[edge * 3] != 0) == 1 &&
                    plan.Choices[mounds[0].Edge * 3] == 3 && !request.Contains("~") &&
                    plan.Choices[mounds[0].Edge * 3 + 1] / 4 / 11 == (layout == "Crest" ? 1 : 2),
                    "The disposable comparison requires one inward cut and the specified single mound.");
                m_SingleMoundLayout = layout;
                Log($"SINGLE_MOUND_APPROVED_LAYOUT layout={layout} edge={mounds[0].Edge + 1} center={mounds[0].Center} radius={mounds[0].Radius:F3}");
            }
            string packet = request;
            string finishPath = Output("second-site-corner-finish.txt");
            if (File.Exists(finishPath))
            {
                packet = File.ReadAllText(finishPath).Trim();
                Require(packet.StartsWith(request + "^", StringComparison.Ordinal) ||
                    packet.StartsWith(request + "#", StringComparison.Ordinal),
                    "The corner finish is for a different grading draft.");
            }
            m_SecondSiteDraftQueued = World.GetExistingSystemManaged<LandfillLifecycleUISystem>()
                .QueueSecondSiteDraft(m_Facility, packet);
            if (m_SecondSiteDraftQueued) Log($"SECOND_SITE_DRAFT_QUEUED facility={m_Facility}");
        }


        private void FindNewRatioSite()
        {
            if (!File.Exists(Output("accept-new-site.txt"))) return;
            m_CheckFrame = UnityEngine.Time.frameCount + 120;
            using var sites = GetEntityQuery(ComponentType.ReadOnly<Storage>(), ComponentType.ReadOnly<Owner>(),
                ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>()).ToEntityArray(Allocator.Temp);
            var prefabs = World.GetExistingSystemManaged<PrefabSystem>();
            Entity found = Entity.Null;
            foreach (Entity lot in sites)
            {
                if (m_OriginalTrialSites.Contains(lot) || !TryReadRatioSite(lot, prefabs, out Entity facility)) continue;
                Require(found == Entity.Null || found == facility, "More than one new landfill was placed in the disposable city.");
                found = facility;
            }
            if (found == Entity.Null) return;
            var target = EntityManager.GetComponentData<Game.Objects.Transform>(found).m_Position.xz;
            File.WriteAllText(Output("target-xz.txt"), FormattableString.Invariant($"{target.x:R},{target.y:R}"));
            ExportRatioSiteInventory(sites, prefabs);
            m_Simulation.selectedSpeed = 0f;
            SaveCopy(secondSiteSetup: true);
        }

        private float2[] ReadSecondSiteFillProbes()
        {
            float2[] nodes = EntityManager.GetBuffer<Node>(m_WasteArea, true).AsNativeArray().ToArray()
                .Select(node => node.m_Position.xz).ToArray();
            float2[] probes = EntityManager.GetBuffer<Triangle>(m_WasteArea, true).AsNativeArray().ToArray()
                .Select(triangle => triangle.m_Indices)
                .Select(indices =>
                {
                    float2 a = nodes[indices.x], b = nodes[indices.y], c = nodes[indices.z];
                    return (center: (a + b + c) / 3f, area: math.abs(math.cross(new float3(b - a, 0f), new float3(c - a, 0f)).z));
                })
                .Where(triangle => triangle.area > 0f).OrderByDescending(triangle => triangle.area)
                .Take(4).Select(triangle => triangle.center).ToArray();
            Require(probes.Length > 0, "The second landfill has no native interior terrain probes.");
            return probes;
        }

        private float2 ReadSecondSitePosition(string path = null)
        {
            string[] coordinates = File.ReadAllText(path ?? Output("target-xz.txt")).Trim().Split(',');
            Require(coordinates.Length == 2, "The second landfill needs a recorded world position.");
            var target = new float2(float.Parse(coordinates[0], CultureInfo.InvariantCulture),
                float.Parse(coordinates[1], CultureInfo.InvariantCulture));
            Require(math.all(math.isfinite(target)) && math.distance(target, new float2(-133.657f, -1923.873f)) > 1f,
                "The second landfill must be distinct from the original SouthMountainT test site.");
            return target;
        }

        private void ExportRatioSiteInventory(NativeArray<Entity> sites, PrefabSystem prefabs)
        {
            using var writer = File.CreateText(Output("site-inventory.txt"));
            foreach (Entity lot in sites)
            {
                if (!TryReadRatioSite(lot, prefabs, out Entity facility)) continue;

                float2 position = EntityManager.GetComponentData<Game.Objects.Transform>(facility).m_Position.xz;
                float2[] outline = EntityManager.GetBuffer<Node>(lot, true).AsNativeArray().ToArray()
                    .Select(node => node.m_Position.xz).ToArray();
                if (outline.Length < 3) continue;
                var closure = World.GetExistingSystemManaged<LandfillClosureSystem>();
                if (!closure.TryReadStorage(facility, out long waste, out long capacity)) continue;
                int gaps = 0;
                for (int edge = 0; edge < outline.Length; edge++)
                {
                    bool fenced = false;
                    foreach (var lane in EntityManager.GetBuffer<Game.Net.SubLane>(lot, true))
                        if (TryPhysicalFence(lane.m_SubLane, lot, out var curve) &&
                            SameTimedEndpoints(curve.m_Bezier, outline[edge], outline[(edge + 1) % outline.Length]))
                            fenced = true;
                    if (!fenced) gaps++;
                }
                writer.WriteLine(FormattableString.Invariant(
                    $"site={position.x:R},{position.y:R} phase={closure.GetPhase(facility)} storage={waste}/{capacity} edges={outline.Length} gapEdges={gaps}"));
                writer.WriteLine(string.Join(" ", outline.Select(point => FormattableString.Invariant($"{point.x:R},{point.y:R}"))));
            }
        }

        private bool TryReadRatioSite(Entity lot, PrefabSystem prefabs, out Entity facility)
        {
            facility = EntityManager.GetComponentData<Owner>(lot).m_Owner;
            return EntityManager.HasComponent<Game.Objects.Transform>(facility) &&
                EntityManager.HasComponent<PrefabRef>(facility) && EntityManager.HasComponent<PrefabRef>(lot) &&
                EntityManager.HasBuffer<Node>(lot) && EntityManager.HasBuffer<Game.Net.SubLane>(lot) &&
                prefabs.TryGetPrefab(EntityManager.GetComponentData<PrefabRef>(facility).m_Prefab, out PrefabBase building) &&
                building.name == "Landfill01" &&
                prefabs.TryGetPrefab(EntityManager.GetComponentData<PrefabRef>(lot).m_Prefab, out PrefabBase area) &&
                area.name == "Landfill Site Lot";
        }
    }
}
#endif
