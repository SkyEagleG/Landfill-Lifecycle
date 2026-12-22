#if LANDFILL_PREPARATION_TRIAL
using System;
using System.Collections.Generic;
using System.IO;
using Game.Areas;
using Game.Simulation;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    public sealed partial class LandfillPreparationTrial
    {
        private struct GroundSupport
        {
            internal float3 OriginalNode;
            internal float BaselineGround, PlannedGround;
        }

        private GroundSupport[] m_PerimeterGroundSupports;
        private bool m_PerimeterGroundCorrectionBlocked;

        private bool TestPerimeterCurveCorrector() =>
            m_PerimeterCornerTrial && File.Exists(Output("perimeter-curve-corrector-test.txt"));

        private void CapturePerimeterGroundSupports(ref TerrainHeightData terrain)
        {
            var nodes = EntityManager.GetBuffer<Node>(m_WasteArea, true);
            var planned = new Dictionary<int2, float>();
            foreach (var patch in m_RatioPatches)
                for (int i = 0; i < patch.Before.Length; i++)
                    if (patch.Before[i] != patch.After[i])
                        planned[RatioPixel(patch, i)] = (patch.After[i] - patch.Before[i]) / terrain.scale.y;
            m_PerimeterGroundSupports = new GroundSupport[nodes.Length];
            m_PerimeterGroundCorrectionBlocked = false;
            var details = new List<string> { "node,pixelX,pixelZ,weight,baselineHeightM,approvedHeightM" };
            for (int index = 0; index < nodes.Length; index++)
            {
                var node = nodes[index];
                if (node.m_Elevation != float.MinValue) continue;
                float2 coordinate = TerrainUtils.ToHeightmapSpace(ref terrain, node.m_Position).xz;
                int2 lower = (int2)math.floor(coordinate);
                float2 fraction = coordinate - lower;
                Require(math.all(lower >= 0) && math.all(lower + 1 < terrain.resolution.xz),
                    "The protected grounding sample lies outside the native heightmap.");
                float approved = 0f;
                for (int z = 0; z <= 1; z++)
                for (int x = 0; x <= 1; x++)
                {
                    int2 pixel = lower + new int2(x, z);
                    float weight = (x == 0 ? 1f - fraction.x : fraction.x) * (z == 0 ? 1f - fraction.y : fraction.y);
                    float baseline = TerrainUtils.ToWorldSpace(ref terrain, terrain.heights[pixel.y * terrain.resolution.x + pixel.x]);
                    planned.TryGetValue(pixel, out float change);
                    approved += weight * (baseline + change);
                    details.Add(FormattableString.Invariant($"{index + 1},{pixel.x},{pixel.y},{weight:F8},{baseline:F5},{baseline + change:F5}"));
                }
                m_PerimeterGroundSupports[index] = new GroundSupport { OriginalNode = node.m_Position,
                    BaselineGround = TerrainUtils.SampleHeight(ref terrain, node.m_Position), PlannedGround = approved };
            }
            File.WriteAllLines(Output("protected-node-support-cells.csv"), details);
        }

        private string CheckPerimeterGroundCorrection()
        {
            var nodes = EntityManager.GetBuffer<Node>(m_WasteArea, true);
            if (m_PerimeterGroundSupports?.Length != nodes.Length) return "";
            var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
            var rows = new List<string> { "node,x,z,originalNodeM,originalGroundM,approvedGroundM,nativeGroundM,nativeNodeM,minDesignChangeToProtectM,worksWithinBothGuards" };
            string conflict = "";
            for (int index = 0; index < nodes.Length; index++)
            {
                var support = m_PerimeterGroundSupports[index];
                var node = nodes[index];
                if (node.m_Elevation != float.MinValue || !math.all(support.OriginalNode.xz == node.m_Position.xz) ||
                    math.abs(support.OriginalNode.y - node.m_Position.y) < CornerDesignHeightTolerance) continue;
                float observedGround = TerrainUtils.SampleHeight(ref terrain, node.m_Position);
                // A grounded node uses a convex weighted sum of four samples. Moving every
                // sample within the design guard can move that sum by at most the same limit.
                float minDesignChange = math.max(0f, math.abs(support.OriginalNode.y - support.PlannedGround) - CornerDesignHeightTolerance);
                bool withinBothGuards = minDesignChange < CornerDesignHeightTolerance;
                bool followsGround = math.abs(node.m_Position.y - observedGround) < .02f &&
                    math.abs(support.OriginalNode.y - support.BaselineGround) < .02f;
                rows.Add(FormattableString.Invariant($"{index + 1},{node.m_Position.x:F5},{node.m_Position.z:F5},{support.OriginalNode.y:F5},{support.BaselineGround:F5},{support.PlannedGround:F5},{observedGround:F5},{node.m_Position.y:F5},{minDesignChange:F5},{withinBothGuards}"));
                Log($"PERIMETER_GROUNDED_CORRECTION node={index + 1} originalY={support.OriginalNode.y:F5} approvedGroundY={support.PlannedGround:F5} liveY={node.m_Position.y:F5} liveGroundY={observedGround:F5} minDesignChangeM={minDesignChange:F5} followsGround={followsGround} withinBothGuards={withinBothGuards}");
                if (!withinBothGuards && followsGround)
                {
                    m_PerimeterGroundCorrectionBlocked = true;
                    conflict = FormattableString.Invariant($"Grounding the stock fence and access lane at landfill area node {index + 1} would need more than {minDesignChange:F2} m of change from the original approved terrain, beyond the 0.50 m guard.");
                }
            }
            File.WriteAllLines(Output("perimeter-grounded-correction.csv"), rows);
            return conflict;
        }
    }
}
#endif
