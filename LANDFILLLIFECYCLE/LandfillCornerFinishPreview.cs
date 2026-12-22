#if LANDFILL_PREPARATION_TRIAL
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Colossal.Mathematics;
using Game.Areas;
using Game.Prefabs;
using Game.Rendering;
using Game.Simulation;
using Game.Tools;
using Unity.Entities;
using Unity.Mathematics;
using UTime = UnityEngine.Time;

namespace LANDFILLLIFECYCLE
{
    public sealed partial class LandfillPreparationTrial
    {
        private bool m_CornerFinishPreview;
        private bool m_CornerFenceAnchored;
        private readonly struct CornerFenceAnchor
        {
            internal readonly Entity Stock;
            internal readonly Bezier4x3 Curve;
            internal readonly float Station;
            internal readonly bool CornerAtStart;
            internal float3 Point => MathUtils.Position(Curve, Station);

            internal CornerFenceAnchor(Entity stock, Bezier4x3 curve, float station, bool cornerAtStart)
            {
                Stock = stock;
                Curve = curve;
                Station = station;
                CornerAtStart = cornerAtStart;
            }
        }

        private bool TryStartCornerFinishPreview(string approved)
        {
            string path = Output("corner-finish-preview.txt");
            if (!File.Exists(path)) return false;
            Require(TestsCorner4Outward && m_Reload && m_Simulation.selectedSpeed == 0f,
                "The corner preview requires the verified disposable outward grade.");
            var draft = EntityManager.GetComponentData<LandfillPreparationDraft>(m_Facility);
            string packet = File.ReadAllText(path).Trim();
            int separator = packet.IndexOf('^');
            Require(separator >= 0 && packet.Substring(0, separator) == approved,
                "The finish packet does not correspond to the reloaded grade.");
            Require(m_Preparation.TryPrepareCornerFinish(m_Facility, draft, packet.Substring(separator + 1), out var plans) &&
                plans.Count == 1, "The finish packet needs one valid exterior corner.");
            StartCornerFinish(plans[0], File.Exists(Output("corner-finish-commit.txt")));
            return true;
        }

        private void StartCornerFinish(LandfillCornerFinish corner, bool commit)
        {
            var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
            var outline = EntityManager.GetBuffer<LandfillPreparationOutline>(m_Facility, true);
            m_ConnectedPlateauExterior = false;
            if (commit && m_ApprovedCornerFinish)
                corner = ConnectPlateauExterior(corner, outline, ref terrain);
            m_PreviewCorner = corner;
            int before = (corner.Node + outline.Length - 1) % outline.Length;
            int after = (corner.Node + 1) % outline.Length;
            float2 origin = outline[corner.Node].Position.xz;
            var route = new List<float3>();
            bool incoming = TryCornerFenceAnchor(origin, outline[before].Position.xz, corner.Fence[0], out var start);
            bool outgoing = TryCornerFenceAnchor(origin, outline[after].Position.xz, corner.Fence[corner.Fence.Length - 1], out var end);
            m_CornerFenceAnchored = incoming && outgoing && start.Stock != end.Stock;
            if (m_CornerFenceAnchored) route.Add(start.Point);
            foreach (float2 point in corner.Fence)
            {
                float3 vertex = AtPhysicalPoint(point);
                vertex.y = TerrainUtils.SampleHeight(ref terrain, vertex);
                Require(math.all(math.isfinite(vertex)), "The fence route leaves the native terrain.");
                route.Add(vertex);
            }
            if (m_CornerFenceAnchored) route.Add(end.Point);
            var curves = new List<Bezier4x3>();
            for (int i = 1; i < route.Count; i++)
            {
                float3 a = route[i - 1], d = route[i];
                if (math.distancesq(a, d) < .000001f) continue;
                var b = math.lerp(a, d, 1f / 3f);
                var c = math.lerp(a, d, 2f / 3f);
                b.y = TerrainUtils.SampleHeight(ref terrain, b);
                c.y = TerrainUtils.SampleHeight(ref terrain, c);
                curves.Add(new Bezier4x3(a, b, c, d));
            }
            File.WriteAllLines(Output("corner-fence-preview-curves.txt"), curves.Select(DescribeFenceCurve));
            Log($"CORNER_FENCE_PREVIEW node={corner.Node + 1} spans={curves.Count} incoming={incoming} outgoing={outgoing} anchored={m_CornerFenceAnchored}");
            if (commit)
            {
                Require(m_CornerFenceAnchored, "Neither stock fence can be replaced until both anchors are valid.");
                if (corner.Surface.Length == 0 || m_ConnectedPlateauExterior)
                {
                    var water = m_PhysicalWater.GetSurfaceData(out var waterReady);
                    waterReady.Complete();
                    Require(water.isCreated && water.hasDepths, "Wait for the water survey before replacing the corner fence.");
                    foreach (var curve in curves)
                    {
                        int stations = math.max(1, (int)math.ceil(math.distance(curve.a.xz, curve.d.xz)));
                        for (int i = 0; i <= stations; i++)
                        {
                            float3 point = MathUtils.Position(curve, (float)i / stations);
                            Require(m_Preparation.PhysicalPerimeterCellClear(m_Facility, point.xz, .5f, out string obstacle),
                                string.IsNullOrEmpty(obstacle) ? "Survey the replacement fence corridor before removing the stock fence." :
                                    $"The replacement corner fence corridor conflicts with {obstacle}.");
                            Require(WaterUtils.SampleDepth(ref water, point) < .05f,
                                "The replacement corner fence corridor reaches water.");
                        }
                    }
                }
                PrepareCornerPlacement(corner, start, end, curves);
                if (m_ApprovedCornerFinish)
                {
                    if (corner.Surface.Length > 0) ReadCornerSurface(corner);
                    OpenApprovedCornerFence();
                    return;
                }
            }
            if (corner.Surface.Length == 0)
            {
                Require(curves.Count >= 2 && m_CornerFenceAnchored, "The fence-only corner needs two safe anchors.");
                if (commit) CompleteCornerPlacement();
                else Finish("CORNER_FENCE_ROUTE_VIA_ORIGINAL_NODE_VERIFIED");
                return;
            }

            ReadCornerSurface(corner);
            StartCornerSurfaceTool();
        }

        private void StartCornerSurfaceTool()
        {
            m_ShoulderTools = World.GetExistingSystemManaged<ToolSystem>();
            Require(m_ShoulderTools.activeTool is DefaultToolSystem, "Another tool is active.");
            m_ShoulderTools.selected = Entity.Null;
            m_ShoulderTool = World.GetOrCreateSystemManaged<LandfillSurfaceTool>();
            m_ShoulderTools.activeTool = m_ShoulderTool;
            m_CornerFinishPreview = true;
            m_TimedClockDeadline = DateTime.UtcNow.AddSeconds(15);
            m_CheckFrame = UTime.frameCount + 12;
            m_Step = Step.ShoulderEmit;
        }

        private bool TryCornerFenceAnchor(float2 node, float2 neighbor, float2 routeEnd,
            out CornerFenceAnchor anchor)
        {
            anchor = default;
            float2 edge = neighbor - node;
            float length = math.length(edge);
            if (length < .2f) return false;
            float2 direction = edge / length;
            float offset = math.dot(routeEnd - node, direction);
            if (offset <= .05f || offset >= length - .05f) return false;
            float2 point = node + direction * offset;
            foreach (var reference in EntityManager.GetBuffer<Game.Net.SubLane>(m_WasteArea, true))
            {
                Entity stock = reference.m_SubLane;
                if (!TryPhysicalFence(stock, out var curve) || EntityManager.HasComponent<Game.Common.Overridden>(stock) ||
                    EntityManager.HasBuffer<Game.Net.CutRange>(stock) && EntityManager.GetBuffer<Game.Net.CutRange>(stock, true).Length > 0)
                    continue;
                if (MathUtils.Distance(curve.m_Bezier.xz, point, out float t) > .20f || t <= .001f || t >= .999f ||
                    math.min(math.distance(node, curve.m_Bezier.a.xz), math.distance(node, curve.m_Bezier.d.xz)) > .20f)
                    continue;
                if (anchor.Stock != Entity.Null) return false;
                anchor = new CornerFenceAnchor(stock, curve.m_Bezier, t,
                    math.distance(node, curve.m_Bezier.a.xz) < math.distance(node, curve.m_Bezier.d.xz));
            }
            return anchor.Stock != Entity.Null;
        }

        private void ClearCornerFinishPreview()
        {
            if (EntityManager.Exists(m_ShoulderDefinition) && !EntityManager.HasComponent<Game.Common.Deleted>(m_ShoulderDefinition))
                EntityManager.AddComponent<Game.Common.Deleted>(m_ShoulderDefinition);
            if (m_ShoulderTool != null && m_ShoulderTools.activeTool == m_ShoulderTool)
                m_ShoulderTools.activeTool = World.GetExistingSystemManaged<DefaultToolSystem>();
        }

        private void VerifyCornerPreviewCleared()
        {
            using var previews = GetEntityQuery(ComponentType.ReadOnly<Temp>(), ComponentType.Exclude<Game.Common.Deleted>());
            Require(DateTime.UtcNow < m_Deadline, "The corner surface preview did not clear.");
            if (!previews.IsEmptyIgnoreFilter) return;
            Require(!RecordSecondSiteProtectionDifference("corner-finish-preview"),
                "A stock fence, storage outline or access lane changed during the preview.");
            VerifyMixedGround("corner-finish-preview");
            Finish(m_CornerFenceAnchored ? "CORNER_FINISH_PREVIEW_VERIFIED" : "CORNER_SURFACE_PREVIEW_VERIFIED_FENCE_NEEDS_TIE_IN");
        }
    }
}
#endif
