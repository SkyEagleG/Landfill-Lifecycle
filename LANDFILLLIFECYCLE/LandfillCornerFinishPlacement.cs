#if LANDFILL_PREPARATION_TRIAL
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Colossal.Mathematics;
using Game.Areas;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using SubLane = Game.Net.SubLane;
using UTime = UnityEngine.Time;

namespace LANDFILLLIFECYCLE
{
    public sealed partial class LandfillPreparationTrial
    {
        private LandfillCornerFinish m_PreviewCorner;
        private bool m_CornerFinishCommit, m_CornerFinishReload;
        private bool m_ApprovedCornerFinish;
        private bool m_ApprovedCornerGradeWritten;
        private DateTime m_CornerPhaseReadyAt;
        private bool m_StartingVerifiedCornerCap;
        private bool m_RunningCornerCap, m_SavingFinishedCornerCap;
        private Entity m_PlateauLastRetriedCover;
        private bool FullCornerCapacity => File.Exists(Output("corner-full-capacity.txt"));
        private bool CapturesApprovedCornerHandoff => File.Exists(Output("corner-cap-handoff.txt"));
        internal bool AllowsDisposableCornerCap(Entity facility) =>
            m_StartingVerifiedCornerCap && facility == m_Facility && TestsCorner4Outward && CapturesApprovedCornerHandoff && !FullCornerCapacity;
        private Bezier4x3[] m_CornerPlacementCurves;
        private Entity[] m_CornerStockLanes;
        private Entity[] m_OpenedCornerTemplates;
        private Entity[] m_ApprovedCornerLanes;
        private LandfillTimedSection[] m_CornerStockSections;
        private int m_CornerPathStart;
        private UnityEngine.AsyncOperation m_CornerAssetCleanup;
        private bool m_TestRegularFenceHold;
        private Entity m_CornerStockProbe;

        private void ReadCornerSurface(LandfillCornerFinish corner)
        {
            var surface = World.GetExistingSystemManaged<LandfillSurfacePrototype>();
            if (corner.Dirt)
                Require(surface.TryResolveGradingDirt(out m_ShoulderPrefab), "The dirt surface prefab is unavailable.");
            else
            {
                var prefabs = World.GetExistingSystemManaged<PrefabSystem>();
                Require(prefabs.TryGetPrefab(new PrefabID(nameof(SurfacePrefab), PhysicalSurfacePrefab), out var prefab),
                    "The landfill surface prefab is unavailable.");
                m_ShoulderPrefab = prefabs.GetEntity(prefab);
            }
            m_ShoulderRing = new float2[corner.Surface.Length];
            for (int i = 0; i < corner.Surface.Length; i++) m_ShoulderRing[i] = corner.Surface[i];
            m_ShoulderLayer = SurfaceLayer.Above;
        }

        private void PrepareCornerPlacement(LandfillCornerFinish corner, CornerFenceAnchor start, CornerFenceAnchor end,
            List<Bezier4x3> route)
        {
            Require(m_ApprovedCornerFinish || !EntityManager.HasBuffer<LandfillCornerFinish>(m_Facility),
                "This disposable checkpoint already has recorded corner work.");
            Require(route.Count > 1 && route.Count <= (m_ConnectedPlateauExterior ? 40 : 20),
                "The approved corner route has an unexpected span count.");
            m_CornerStockLanes = new[] { start.Stock, end.Stock };
            int count = EntityManager.GetBuffer<LandfillPreparationOutline>(m_Facility, true).Length;
            m_CornerStockSections = new[]
            {
                new LandfillTimedSection { Edge = (corner.Node + count - 1) % count, Stock = start.Curve },
                new LandfillTimedSection { Edge = corner.Node, Stock = end.Curve }
            };
            foreach (var reference in EntityManager.GetBuffer<SubLane>(m_WasteArea, true))
                Require(!EntityManager.HasComponent<LandfillTimedFencePiece>(reference.m_SubLane),
                    "Existing mod-owned fence spans need to be resolved before this placement.");
            var occupied = new HashSet<int>();
            foreach (var reference in EntityManager.GetBuffer<SubLane>(m_WasteArea, true))
            {
                if (!EntityManager.HasComponent<Lane>(reference.m_SubLane)) continue;
                Lane lane = EntityManager.GetComponentData<Lane>(reference.m_SubLane);
                occupied.Add(lane.m_StartNode.GetLaneIndex());
                occupied.Add(lane.m_MiddleNode.GetLaneIndex());
                occupied.Add(lane.m_EndNode.GetLaneIndex());
            }
            route.Insert(0, CornerFlank(start, towardAnchor: true));
            route.Add(CornerFlank(end, towardAnchor: false));
            if (TestsPlateauFill) route = FitPlateauFence(route);
            int needed = route.Count * 3;
            for (int startNode = 64000; startNode + needed < ushort.MaxValue; startNode += needed)
            {
                if (Enumerable.Range(startNode, needed).Any(occupied.Contains)) continue;
                m_CornerPathStart = startNode;
                break;
            }
            Require(m_CornerPathStart != 0, "The trial could not allocate unique fence path nodes.");
            for (int i = 1; i < route.Count; i++)
                Require(math.distance(route[i - 1].d, route[i].a) < .005f, "A new fence span does not meet its neighbor.");
            m_CornerPlacementCurves = route.ToArray();
            m_CornerFinishCommit = true;
        }

        private static Bezier4x3 CornerFlank(CornerFenceAnchor anchor, bool towardAnchor)
        {
            var limits = anchor.CornerAtStart ? new Bounds1(anchor.Station, 1f) : new Bounds1(0f, anchor.Station);
            var flank = MathUtils.Cut(anchor.Curve, limits);
            return anchor.CornerAtStart == towardAnchor ? new Bezier4x3(flank.d, flank.c, flank.b, flank.a) : flank;
        }

        private void OpenApprovedCornerFence()
        {
            Require(!RecordSecondSiteProtectionDifference("before-opening-corner-fence"),
                "The surveyed landfill perimeter changed before opening.");
            m_TimedSections = m_CornerStockSections;
            File.WriteAllLines(Output("protected-timed.txt"), ReadTimedProtected());
            RecordTimedGaps(EntityManager.GetBuffer<LandfillPreparationOutline>(m_Facility, true)
                .AsNativeArray().ToArray().Select(node => node.Position.xz).ToArray(), verify: false);
            m_OpenedCornerTemplates = new Entity[m_CornerStockLanes.Length];
            for (int i = 0; i < m_CornerStockLanes.Length; i++)
            {
                Entity template = EntityManager.Instantiate(m_CornerStockLanes[i]);
                m_OpenedCornerTemplates[i] = template;
                EntityManager.AddComponent<Disabled>(template);
            }
            foreach (Entity stock in m_CornerStockLanes) EntityManager.AddComponent<Deleted>(stock);
            AdvanceMultiEdgeStage(TimedPreparationStage.Open);
        }

        private void FinishApprovedCornerGrade()
        {
            var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
            for (int i = 0; i < m_ApprovedCornerLanes.Length; i++)
            {
                var old = m_CornerPlacementCurves[i];
                var fitted = TestsPlateauFill ? FitPlateauFenceSpan(ref terrain, old) : new Bezier4x3(
                    OnGround(old.a), OnGround(old.b), OnGround(old.c), OnGround(old.d));
                Entity lane = m_ApprovedCornerLanes[i];
                Require(LiveFenceLane(lane), "A replacement fence span disappeared during grading.");
                EntityManager.SetComponentData(lane, new Curve { m_Bezier = fitted, m_Length = MathUtils.Length(fitted) });
                if (!EntityManager.HasComponent<Updated>(lane)) EntityManager.AddComponent<Updated>(lane);
                m_CornerPlacementCurves[i] = fitted;
            }
            File.WriteAllLines(Output("corner-placement-fence.txt"), m_CornerPlacementCurves.Select(DescribeFenceCurve));
            m_Step = Step.CornerPlacementVerification;
            m_CheckFrame = UTime.frameCount + 12;
            m_Deadline = DateTime.UtcNow.AddSeconds(35);
            Log($"CORNER_FENCE_FITTED_AFTER_GRADE spans={m_ApprovedCornerLanes.Length}");

            float3 OnGround(float3 point)
            {
                point.y = TerrainUtils.SampleHeight(ref terrain, point);
                return point;
            }
        }

        private bool LiveFenceLane(Entity entity) => EntityManager.Exists(entity) && !EntityManager.HasComponent<Deleted>(entity);

        private void RestoreOpenedCornerFence()
        {
            if (m_OpenedCornerTemplates == null) return;
            if (m_ApprovedCornerGradeWritten) WriteRatioPatches(graded: false);
            m_ApprovedCornerGradeWritten = false;
            if (m_ApprovedCornerLanes != null)
                foreach (Entity lane in m_ApprovedCornerLanes)
                    if (LiveFenceLane(lane)) EntityManager.AddComponent<Deleted>(lane);
            if (m_PreviewCorner.Surface.Length > 0 && LiveFenceLane(m_ShoulderEntity) &&
                !EntityManager.HasComponent<Temp>(m_ShoulderEntity))
                EntityManager.AddComponent<Deleted>(m_ShoulderEntity);
            if (EntityManager.HasBuffer<LandfillCornerFenceHold>(m_WasteArea))
            {
                var holds = EntityManager.GetBuffer<LandfillCornerFenceHold>(m_WasteArea);
                for (int i = holds.Length - 1; i >= 0; i--)
                    if (LandfillCornerFenceHold.SameFootprint(holds[i].Incoming, m_CornerStockSections[0].Stock) &&
                        LandfillCornerFenceHold.SameFootprint(holds[i].Outgoing, m_CornerStockSections[1].Stock))
                        holds.RemoveAt(i);
            }
            for (int i = 0; i < m_OpenedCornerTemplates.Length; i++)
            {
                Entity original = m_CornerStockLanes[i], template = m_OpenedCornerTemplates[i];
                if (template == Entity.Null || !EntityManager.Exists(template)) continue;
                if (EntityManager.Exists(original))
                {
                    if (EntityManager.HasComponent<Deleted>(original)) EntityManager.RemoveComponent<Deleted>(original);
                    EntityManager.DestroyEntity(template);
                }
                else
                {
                    EntityManager.RemoveComponent<Disabled>(template);
                    if (!EntityManager.HasComponent<Created>(template)) EntityManager.AddComponent<Created>(template);
                    if (!EntityManager.HasComponent<Updated>(template)) EntityManager.AddComponent<Updated>(template);
                }
            }
            m_OpenedCornerTemplates = null;
            m_ApprovedCornerLanes = null;
            m_CornerFinishCommit = false;
        }

        private void CompleteCornerPlacement()
        {
            Require((m_PreviewCorner.Surface.Length == 0 || IsShoulderSurface(m_ShoulderEntity)) &&
                !RecordSecondSiteProtectionDifference("before-corner-fence"),
                "The surface or the original stock fences changed before replacement.");
            if (m_PreviewCorner.Surface.Length != 0)
            {
                EntityManager.AddComponentData(m_ShoulderEntity,
                    new LandfillTimedSurface { Facility = m_Facility, Section = m_PreviewCorner.Node });
                World.GetExistingSystemManaged<LandfillSurfacePrototype>().RegisterExteriorCover(m_ShoulderEntity,
                    m_Facility, m_PreviewCorner.Node, corner: true, dirt: m_PreviewCorner.Dirt);
            }
            var hold = new LandfillCornerFenceHold
            {
                Incoming = m_CornerStockSections[0].Stock,
                Outgoing = m_CornerStockSections[1].Stock
            };
            if (m_ApprovedCornerFinish) m_ApprovedCornerLanes = new Entity[m_CornerPlacementCurves.Length];
            var templates = m_OpenedCornerTemplates ?? m_CornerStockLanes;
            for (int i = 0; i < m_CornerPlacementCurves.Length; i++)
            {
                Entity source = templates[i == m_CornerPlacementCurves.Length - 1 ? 1 : 0];
                Entity replacement = CloneTimedFence(source, m_WasteArea, m_PreviewCorner.Node, i,
                    m_CornerPlacementCurves[i], firstPathNode: m_CornerPathStart + i * 3);
                hold.Replacements.Add(replacement);
                if (m_ApprovedCornerFinish) m_ApprovedCornerLanes[i] = replacement;
            }
            if (!EntityManager.HasBuffer<LandfillCornerFenceHold>(m_WasteArea))
                EntityManager.AddBuffer<LandfillCornerFenceHold>(m_WasteArea);
            EntityManager.GetBuffer<LandfillCornerFenceHold>(m_WasteArea).Add(hold);
            m_TimedSections = m_CornerStockSections;
            File.WriteAllLines(Output("corner-placement-protected.txt"), ReadTimedProtected());
            File.WriteAllLines(Output("corner-placement-stock.txt"), m_CornerStockSections.Select(section =>
                FormattableString.Invariant($"{section.Edge}|{DescribeFenceCurve(section.Stock)}")));
            File.WriteAllLines(Output("corner-placement-fence.txt"), m_CornerPlacementCurves.Select(DescribeFenceCurve));
            File.WriteAllText(Output("corner-placement-storage.txt"),
                EntityManager.GetComponentData<Storage>(m_WasteArea).m_Amount.ToString(CultureInfo.InvariantCulture));
            if (m_ApprovedCornerFinish)
            {
                if (m_ConnectedPlateauExterior)
                {
                    var approvedCorners = EntityManager.GetBuffer<LandfillCornerFinish>(m_Facility);
                    approvedCorners[0] = m_PreviewCorner;
                }
                AdvanceMultiEdgeStage(TimedPreparationStage.Fenced);
                return;
            }
            foreach (Entity stock in m_CornerStockLanes) EntityManager.AddComponent<Deleted>(stock);
            EntityManager.AddBuffer<LandfillCornerFinish>(m_Facility).Add(m_PreviewCorner);
            m_Step = Step.CornerPlacementVerification;
            m_CheckFrame = UTime.frameCount + 50;
            m_Deadline = DateTime.UtcNow.AddSeconds(35);
        }

        private void LoadCornerPlacementVerification()
        {
            var corners = EntityManager.GetBuffer<LandfillCornerFinish>(m_Facility, true);
            Require(corners.Length == 1, "The saved corner finish is missing or duplicated.");
            m_PreviewCorner = corners[0];
            if (m_PreviewCorner.Surface.Length != 0) ReadCornerSurface(m_PreviewCorner);
            m_TimedSections = File.ReadAllLines(Output("corner-placement-stock.txt")).Select(row =>
            {
                int split = row.IndexOf('|');
                return new LandfillTimedSection { Edge = int.Parse(row.Substring(0, split), CultureInfo.InvariantCulture),
                    Stock = ParseCornerFenceCurve(row.Substring(split + 1)) };
            }).ToArray();
            Require(m_TimedSections.Length == 2, "The two replaced stock fences are missing from the verification record.");
            m_CornerPlacementCurves = File.ReadAllLines(Output("corner-placement-fence.txt")).Select(ParseCornerFenceCurve).ToArray();
            m_CornerFinishReload = true;
            if (File.Exists(Output("corner-finish-regular-guard.txt"))) StageCornerStockProbe();
            m_Step = Step.CornerPlacementVerification;
            m_CheckFrame = UTime.frameCount + 50;
            m_Deadline = DateTime.UtcNow.AddSeconds(35);
        }

        private void StageCornerStockProbe()
        {
            // Upgrade the earlier disposable checkpoint in memory. No normal save is migrated from a trial record.
            var hold = new LandfillCornerFenceHold { Incoming = m_TimedSections[0].Stock, Outgoing = m_TimedSections[1].Stock };
            Entity template = Entity.Null;
            var ordered = new Entity[m_CornerPlacementCurves.Length];
            foreach (var reference in EntityManager.GetBuffer<SubLane>(m_WasteArea, true))
            {
                Entity lane = reference.m_SubLane;
                if (!EntityManager.Exists(lane) || EntityManager.HasComponent<Deleted>(lane)) continue;
                if (TryPhysicalFence(lane, out var stock) && TimedStockSection(stock) < 0) template = lane;
                if (IsUnchangedTimedFence(lane))
                {
                    if (template == Entity.Null) template = lane;
                    continue;
                }
                if (!EntityManager.HasComponent<LandfillTimedFencePiece>(lane)) continue;
                var tag = EntityManager.GetComponentData<LandfillTimedFencePiece>(lane);
                Require(tag.Section == m_PreviewCorner.Node && (uint)tag.Span < ordered.Length &&
                    ordered[tag.Span] == Entity.Null, "The saved replacement route is ambiguous.");
                ordered[tag.Span] = lane;
            }
            Require(template != Entity.Null && ordered.All(lane => lane != Entity.Null),
                "The protected stock fence and all saved replacement spans are needed for the probe.");
            Entity livePrefab = EntityManager.GetComponentData<PrefabRef>(template).m_Prefab;
            foreach (Entity lane in ordered) hold.Replacements.Add(lane);
            if (!EntityManager.HasBuffer<LandfillCornerFenceHold>(m_WasteArea))
            {
                Require(!File.Exists(Output("corner-finish-persisted-hold.txt")),
                    "The native save did not restore the corner fence hold.");
                EntityManager.AddBuffer<LandfillCornerFenceHold>(m_WasteArea).Add(hold);
            }
            else
            {
                var saved = EntityManager.GetBuffer<LandfillCornerFenceHold>(m_WasteArea, true).AsNativeArray().ToArray()
                    .Where(item => item.Replacements.Length > 1 &&
                        LandfillCornerFenceHold.SameFootprint(item.Incoming, hold.Incoming) &&
                        LandfillCornerFenceHold.SameFootprint(item.Outgoing, hold.Outgoing)).ToArray();
                Require(saved.Length == 1, $"Expected one persisted hold for this corner, found {saved.Length}.");
                var restored = saved[0];
                bool livePrefabMatched = ordered.All(lane => EntityManager.HasComponent<PrefabRef>(lane) &&
                    EntityManager.GetComponentData<PrefabRef>(lane).m_Prefab == livePrefab);
                bool incoming = LandfillCornerFenceHold.SameFootprint(restored.Incoming, hold.Incoming);
                bool outgoing = LandfillCornerFenceHold.SameFootprint(restored.Outgoing, hold.Outgoing);
                // Suppression requires all live spans. Their order in this record is immaterial.
                int missing = ordered.Except(restored.Replacements.ToArray()).Count();
                Log($"CORNER_FENCE_HOLD_READBACK livePrefabMatch={livePrefabMatched} incomingMatch={incoming} outgoingMatch={outgoing} savedSpans={restored.Replacements.Length} expectedSpans={ordered.Length} missingRefs={missing}");
                Require(livePrefabMatched && incoming && outgoing && restored.Replacements.Length == ordered.Length && missing == 0,
                    "The saved fence hold did not restore its stock geometry and replacement references. See the readback.");
                Log($"CORNER_FENCE_HOLD_RESTORED spans={ordered.Length}");
            }
            m_TestRegularFenceHold = true;
            m_CornerStockProbe = EntityManager.Instantiate(template);
            if (!EntityManager.HasComponent<Game.Net.SecondaryLane>(m_CornerStockProbe))
                EntityManager.AddComponent<Game.Net.SecondaryLane>(m_CornerStockProbe);
            EntityManager.SetComponentData(m_CornerStockProbe,
                new Curve { m_Bezier = hold.Incoming, m_Length = MathUtils.Length(hold.Incoming) });
            if (!EntityManager.HasComponent<Created>(m_CornerStockProbe)) EntityManager.AddComponent<Created>(m_CornerStockProbe);
            Log($"CORNER_REGULAR_FENCE_PROBE node={m_PreviewCorner.Node + 1} replacementSpans={ordered.Length}");
        }

        private static Bezier4x3 ParseCornerFenceCurve(string text)
        {
            var points = text.Split('|').Select(point =>
            {
                var fields = point.Split(',').Select(value => float.Parse(value, CultureInfo.InvariantCulture)).ToArray();
                return new float3(fields[0], fields[1], fields[2]);
            }).ToArray();
            return new Bezier4x3(points[0], points[1], points[2], points[3]);
        }

        private void VerifyCornerPlacement()
        {
            Require(m_Simulation.selectedSpeed == 0f, "The paused placement verification was interrupted.");
            var remaining = new HashSet<int>(Enumerable.Range(0, m_CornerPlacementCurves.Length));
            foreach (var reference in EntityManager.GetBuffer<SubLane>(m_WasteArea, true))
            {
                Entity lane = reference.m_SubLane;
                Require(!TryPhysicalFence(lane, out var stock) || TimedStockSection(stock) < 0,
                    "A straight stock fence returned through the new corner.");
                if (!EntityManager.HasComponent<LandfillTimedFencePiece>(lane) || EntityManager.HasComponent<Deleted>(lane)) continue;
                if (IsUnchangedTimedFence(lane)) continue;
                var piece = EntityManager.GetComponentData<LandfillTimedFencePiece>(lane);
                Require(piece.Section == m_PreviewCorner.Node && remaining.Remove(piece.Span) &&
                    EntityManager.GetComponentData<Owner>(lane).m_Owner == m_WasteArea &&
                    DescribeFenceCurve(EntityManager.GetComponentData<Curve>(lane).m_Bezier) ==
                    DescribeFenceCurve(m_CornerPlacementCurves[piece.Span]), "A placed fence span changed or was duplicated.");
            }
            if (remaining.Count > 0 && DateTime.UtcNow < m_Deadline) return;
            Require(remaining.Count == 0, "A placed fence span did not register with the landfill.");
            if (m_TestRegularFenceHold)
            {
                var guard = World.GetExistingSystemManaged<LandfillCornerFenceHoldSystem>();
                Require(guard != null && guard.SuppressedCount > 0 &&
                    (!EntityManager.Exists(m_CornerStockProbe) || EntityManager.HasComponent<Deleted>(m_CornerStockProbe)),
                    "The regular game system did not suppress the recreated stock fence.");
                Log($"CORNER_REGULAR_FENCE_VERIFIED suppressed={guard.SuppressedCount}");
            }
            if (m_PreviewCorner.Surface.Length > 0 &&
                (m_SavingFinishedCornerCap || File.Exists(Output("corner-cap-closed-reload.txt"))))
            {
                Require(World.GetExistingSystemManaged<LandfillSurfacePrototype>().VerifyTimedRatioCover(m_Facility, m_WasteArea,
                    Array.Empty<LandfillGradingMound>(), out var grass), "The exterior must match the committed interior Grass stage.");
                m_ShoulderPrefab = EntityManager.GetComponentData<PrefabRef>(grass).m_Prefab;
            }
            using var markers = GetEntityQuery(ComponentType.ReadOnly<LandfillTimedSurface>(), ComponentType.Exclude<Temp>(),
                ComponentType.Exclude<Deleted>()).ToEntityArray(Allocator.Temp);
            int matched = 0;
            foreach (Entity entity in markers)
            {
                var marker = EntityManager.GetComponentData<LandfillTimedSurface>(entity);
                if (marker.Facility != m_Facility || marker.Section != m_PreviewCorner.Node) continue;
                if (m_PreviewCorner.Surface.Length == 0 && (!EntityManager.HasComponent<LandfillExteriorCover>(entity) ||
                    !EntityManager.GetComponentData<LandfillExteriorCover>(entity).Corner)) continue;
                Require(IsShoulderSurface(entity) && !EntityManager.HasComponent<Hidden>(entity) &&
                    EntityManager.GetBuffer<Triangle>(entity, true).Length == m_ShoulderRing.Length - 2,
                    "The native corner surface changed or is hidden.");
                m_ShoulderEntity = entity;
                matched++;
            }
            Require(matched == (m_PreviewCorner.Surface.Length == 0 ? 0 : 1), "The native corner surface is missing or duplicated.");
            Require(ReadTimedProtected().SequenceEqual(File.ReadAllLines(Output("corner-placement-protected.txt"))) &&
                EntityManager.GetComponentData<Storage>(m_WasteArea).m_Amount.ToString(CultureInfo.InvariantCulture) ==
                File.ReadAllText(Output("corner-placement-storage.txt")).Trim(), "An unrelated fence, access lane or landfill value changed.");
            RecordTimedGaps(EntityManager.GetBuffer<LandfillPreparationOutline>(m_Facility, true)
                .AsNativeArray().ToArray().Select(node => node.Position.xz).ToArray(), verify: true);
            VerifyMixedGround(m_CornerFinishReload ? "corner-placement-reload" : "corner-placement");
            if (m_OpenedCornerTemplates != null)
            {
                foreach (Entity template in m_OpenedCornerTemplates) EntityManager.DestroyEntity(template);
                m_OpenedCornerTemplates = null;
                m_ApprovedCornerGradeWritten = false;
            }
            Log($"CORNER_FINISH_PLACEMENT node={m_PreviewCorner.Node + 1} reload={m_CornerFinishReload} spans={m_CornerPlacementCurves.Length} surfaceExact=True accessGapExact=True");
            if (TestsPlateauFill)
            {
                bool closedReload = File.Exists(Output("corner-cap-closed-reload.txt"));
                VerifyPlateauFill(m_SavingFinishedCornerCap ? "after-cap" : closedReload ? "cap-reload" :
                    m_CornerFinishReload ? "reload" : "before-save");
                if (!m_SavingFinishedCornerCap && !closedReload && !m_ConnectedPlateauExterior)
                {
                    if (m_CornerFinishReload)
                    {
                        if (File.Exists(Output("plateau-start-capping.txt"))) StartVerifiedCornerCapping();
                        else Finish("PLATEAU_FILL_RELOAD_VERIFIED");
                        return;
                    }
                    Log($"PLATEAU_FILL_READY_TO_SAVE spans={m_CornerPlacementCurves.Length} accessGapExact=True");
                    m_CornerAssetCleanup = UnityEngine.Resources.UnloadUnusedAssets();
                    m_Step = Step.CornerPlacementSaveReady;
                    m_Deadline = DateTime.UtcNow.AddSeconds(90);
                    return;
                }
            }
            if (m_SavingFinishedCornerCap || File.Exists(Output("corner-cap-closed-reload.txt")))
            {
                VerifyFinishedCornerCap();
                if (m_SavingFinishedCornerCap && TestSeamsBeforeCapping)
                {
                    var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
                    Require(MeasureSeam(ref terrain, "after-cap") <= SeamMaxDepression,
                        "Capping reopened a tested terrain join.");
                }
                if (File.Exists(Output("corner-seam-reload.txt")))
                {
                    ReadCornerSeamAfterReload();
                    Finish("CORNER_SEAM_PILOT_RELOAD_VERIFIED");
                    return;
                }
                if (File.Exists(Output("corner-seam-plan.txt")) && !m_SavingCornerSeam)
                {
                    BeginCornerSeamSurvey();
                    return;
                }
                if (m_SavingCornerSeam)
                {
                    var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
                    Require(MeasureSeam(ref terrain, "after-fence") <= SeamMaxDepression,
                        "The fitted fence reopened the checked terrain join.");
                    m_CornerAssetCleanup = UnityEngine.Resources.UnloadUnusedAssets();
                    m_Step = Step.CornerPlacementSaveReady;
                    m_Deadline = DateTime.UtcNow.AddSeconds(90);
                    return;
                }
                if (!m_SavingFinishedCornerCap)
                {
                    Finish("CORNER_GRASS_CAP_RELOAD_VERIFIED");
                    return;
                }
                m_CornerAssetCleanup = UnityEngine.Resources.UnloadUnusedAssets();
                m_Step = Step.CornerPlacementSaveReady;
                m_Deadline = DateTime.UtcNow.AddSeconds(90);
                return;
            }
            if (m_CornerFinishReload)
            {
                if (CapturesApprovedCornerHandoff)
                {
                    var closure = World.GetExistingSystemManaged<LandfillClosureSystem>();
                    var surface = World.GetExistingSystemManaged<LandfillSurfacePrototype>();
                    Require(closure.GetPhase(m_Facility) == LandfillLifecyclePhase.Capping && surface.HasCappingPlan(m_Facility),
                        "The disposable save did not persist the handoff to Capping.");
                    Log($"CORNER_CAPPING_HANDOFF_RESTORED spans={m_CornerPlacementCurves.Length}");
                }
                if (File.Exists(Output("corner-cap-resume.txt")))
                {
                    ResumeCornerCapping();
                    return;
                }
                Finish("CORNER_FINISH_PLACEMENT_RELOAD_VERIFIED");
            }
            else
            {
                if (m_ApprovedCornerFinish && TestSeamsBeforeCapping)
                {
                    if (!m_SeamComplete)
                    {
                        BeginCornerSeamSurvey();
                        return;
                    }
                    var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
                    Require(MeasureSeam(ref terrain, "after-fence") <= SeamMaxDepression,
                        "The refitted fence reopened the tested terrain join.");
                    m_CornerSeamWritten = false;
                }
                if (m_ApprovedCornerFinish) StartVerifiedCornerCapping();
                if (FullCornerCapacity && m_RunningCornerCap) return;
                if (m_ApprovedCornerFinish && !CapturesApprovedCornerHandoff) return;
                m_CornerAssetCleanup = UnityEngine.Resources.UnloadUnusedAssets();
                m_Step = Step.CornerPlacementSaveReady;
                m_Deadline = DateTime.UtcNow.AddSeconds(90);
            }
        }

        private void ResumeCornerCapping()
        {
            var surface = World.GetExistingSystemManaged<LandfillSurfacePrototype>();
            surface.ResumeCornerCappingTest(m_Facility);
            m_RunningCornerCap = true;
            m_Deadline = DateTime.UtcNow.AddMinutes(5);
            m_Simulation.selectedSpeed = 3f;
            m_Step = Step.CornerCapping;
            Log($"CORNER_CAP_RESUMED facility={m_Facility} speed=3 accelerated=True");
        }

        private void WatchCornerCapping()
        {
            var surface = World.GetExistingSystemManaged<LandfillSurfacePrototype>();
            var closure = World.GetExistingSystemManaged<LandfillClosureSystem>();
            string status = surface.CappingStatus(m_Facility);
            Require(DateTime.UtcNow < m_Deadline, $"The native cover sequence timed out. {status}");
            Require(surface.HasCappingPlan(m_Facility), $"The saved Capping plan stopped. {status}");
            if (surface.CappingPropDecision(m_Facility).Length > 0)
                surface.ChooseCappingProps(m_Facility, 2);
            var cover = EntityManager.GetComponentData<LandfillCappingPlan>(m_Facility).Cover;
            if (TestsPlateauFill && cover != Entity.Null && cover != m_PlateauLastRetriedCover &&
                surface.CanContinueSwap && surface.CanRetryCapping(m_Facility))
            {
                m_PlateauLastRetriedCover = cover;
                Log($"PLATEAU_CAP_RETRY cover={cover} status={status}");
                surface.RetryCapping(m_Facility);
            }
            if (cover != Entity.Null && cover != m_LastRatioCover)
            {
                m_LastRatioCover = cover;
                var prefabs = World.GetExistingSystemManaged<PrefabSystem>();
                Entity prefab = EntityManager.GetComponentData<PrefabRef>(cover).m_Prefab;
                Log($"CORNER_CAP_LAYER prefab={prefabs.GetPrefabName(prefab)} {status}");
            }
            if (closure.GetPhase(m_Facility) != LandfillLifecyclePhase.Closed) return;
            m_Simulation.selectedSpeed = 0f;
            m_SavingFinishedCornerCap = true;
            m_Deadline = DateTime.UtcNow.AddSeconds(35);
            m_CheckFrame = UTime.frameCount + 10;
            m_Step = Step.CornerPlacementVerification;
        }

        private void VerifyFinishedCornerCap()
        {
            var closure = World.GetExistingSystemManaged<LandfillClosureSystem>();
            var surface = World.GetExistingSystemManaged<LandfillSurfacePrototype>();
            bool coverMatches = surface.VerifyTimedRatioCover(m_Facility, m_WasteArea, Array.Empty<LandfillGradingMound>(), out Entity grass);
            Require(closure.GetPhase(m_Facility) == LandfillLifecyclePhase.Closed && coverMatches,
                "The final native Grass cover is missing, hidden or no longer matches the landfill boundary.");
            if (TestsPlateauFill)
            {
                VerifyPlateauCapQuote();
                var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
                var grassNodes = EntityManager.GetBuffer<Game.Areas.Node>(grass, true);
                var grassTriangles = EntityManager.GetBuffer<Triangle>(grass, true);
                var landfillNodes = EntityManager.GetBuffer<Game.Areas.Node>(m_WasteArea, true);
                var landfillTriangles = EntityManager.GetBuffer<Triangle>(m_WasteArea, true);
                bool hasExteriorSurface = m_PreviewCorner.Surface.Length != 0;
                var exteriorNodes = hasExteriorSurface ? EntityManager.GetBuffer<Game.Areas.Node>(m_ShoulderEntity, true) : default;
                var exteriorTriangles = hasExteriorSurface ? EntityManager.GetBuffer<Triangle>(m_ShoulderEntity, true) : default;
                int inside = 0, coveredInside = 0, outside = 0, coveredOutside = 0, cornerGrassOutside = 0;
                foreach (var pixel in m_LivePlateauTestCells.Keys)
                {
                    float2 point = new float2(pixel.x, pixel.y) / terrain.scale.xz - terrain.offset.xz;
                    var position = AtPhysicalPoint(point);
                    bool covered = AreaUtils.IntersectArea(position, .001f, grassNodes, grassTriangles);
                    if (AreaUtils.IntersectArea(position, .001f, landfillNodes, landfillTriangles))
                    {
                        inside++;
                        if (covered) coveredInside++;
                    }
                    else
                    {
                        outside++;
                        if (covered) coveredOutside++;
                        if (hasExteriorSurface && AreaUtils.IntersectArea(position, .001f, exteriorNodes, exteriorTriangles))
                            cornerGrassOutside++;
                    }
                }
                Require(inside > 0 && outside > 0 && inside == coveredInside, "Grass is missing from the graded interior.");
                Log($"PLATEAU_GRASS_FOOTPRINT interiorGradedCells={inside} grassInside={coveredInside} exteriorGradedCells={outside} mainGrassOutside={coveredOutside} cornerGrassOutside={cornerGrassOutside}");
            }
            Log($"CORNER_GRASS_CAP_VERIFIED reload={!m_RunningCornerCap} closed=True spans={m_CornerPlacementCurves.Length} accessGapExact=True");
        }

        private void VerifyPlateauCapQuote()
        {
            var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
            double volume = m_LivePlateauTestCells.Values.Sum(cell => cell.Units) /
                (double)(terrain.scale.x * terrain.scale.y * terrain.scale.z);
            var quoted = EntityManager.GetBuffer<LandfillGradingTopsoil>(m_Facility, true).AsNativeArray().ToArray();
            Require(quoted.Length == 1 && quoted[0].Location == -4 && Math.Abs(quoted[0].Volume - volume) < .01,
                "The approved Corner 4 topsoil quote changed during Capping.");
            Log($"PLATEAU_CAP_QUOTE_VERIFIED topsoilM3={quoted[0].Volume:F3}");
        }

        private void StartVerifiedCornerCapping()
        {
            Require(m_Preparation.TryRead(m_Facility, out var project), "The approved project is missing.");
            project.Phase = PreparationPhase.Ready;
            project.Design = PreparationDesign.KeepGrade;
            project.QuotedRevision = 0;
            EntityManager.SetComponentData(m_Facility, project);
            var surface = World.GetExistingSystemManaged<LandfillSurfacePrototype>();
            if (FullCornerCapacity)
            {
                var closure = World.GetExistingSystemManaged<LandfillClosureSystem>();
                Require(closure.TryReadStorage(m_Facility, out long waste, out long capacity) && waste == capacity,
                    "The landfill is no longer full at the Capping handoff.");
                if (!surface.TileOverrideEnabled(m_Facility)) surface.ToggleTileOverride(m_Facility);
                Log($"FULL_CORNER_NORMAL_CAPPING waste={waste} capacity={capacity} stageTimers={surface.CappingTimeEstimate(m_Facility)}");
            }
            m_StartingVerifiedCornerCap = true;
            try { surface.StartCapping(m_Facility, staged: true); }
            finally { m_StartingVerifiedCornerCap = false; }
            Require(surface.HasCappingPlan(m_Facility), surface.CappingStatus(m_Facility));
            TimedButtonStatus = "";
            float cornerArea = m_PreviewCorner.Surface.Length == 0 ? 0 : EntityManager.GetComponentData<Geometry>(m_ShoulderEntity).m_SurfaceArea;
            Log($"CORNER_CAPPING_HANDOFF_STARTED node={m_PreviewCorner.Node + 1} footprintM2={cornerArea:F2}");
            string estimate = surface.MaterialsEstimate(m_Facility);
            Require(estimate.Contains("\"gradedCorners\":"), "Capping did not receive the verified corner footprint.");
            Log($"CORNER_CAPPING_QUOTE {estimate}");
            if (FullCornerCapacity)
            {
                Require(estimate.Contains("\"gradingTopsoil\":"), "Capping did not receive the imported topsoil quote.");
                if (TestsPlateauFill) VerifyPlateauCapQuote();
                m_RunningCornerCap = true;
                m_Deadline = DateTime.UtcNow.AddMinutes(12);
                m_Simulation.selectedSpeed = 3f;
                m_Step = Step.CornerCapping;
                return;
            }
            if (!CapturesApprovedCornerHandoff)
            {
                m_TimedButton = false;
                m_Step = Step.Off;
            }
        }

        private void SaveCornerPlacementWhenReady()
        {
            Require(DateTime.UtcNow < m_Deadline, "Asset cleanup did not finish before the disposable save.");
            if (!m_CornerAssetCleanup.isDone) return;
            m_CornerAssetCleanup = null;
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Require(m_Simulation.selectedSpeed == 0f, "The paused city changed before saving.");
            Log($"CORNER_FINISH_PRE_SAVE_CLEANUP managedBytes={GC.GetTotalMemory(false)}");
            SaveCopy();
        }
    }
}
#endif
