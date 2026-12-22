#if LANDFILL_PREPARATION_TRIAL
using System;
using System.Linq;
using Game.Areas;
using Game.Common;
using Game.Prefabs;
using Game.Simulation;
using Unity.Mathematics;
using UTime = UnityEngine.Time;

namespace LANDFILLLIFECYCLE
{
    public sealed partial class LandfillPreparationTrial
    {
        private enum TimedRefreshTarget { Survey, Cover }

        // Guarded interior samples from the SouthMountainT fixture.
        private static readonly float2[] TimedFillProbes =
        {
            new float2(76.811f, -2139.223f),
            new float2(-140.190f, -1753.445f),
            new float2(221.478f, -1801.667f),
            new float2(4.477f, -1922.223f)
        };

        private TimedRefreshTarget m_TimedRefreshTarget;
        private float[] m_TimedBeforeFill;
        private int m_TimedFillPercentBefore, m_TimedFillPercentAfter;
        private float2[] m_SecondSiteFillProbes;
        private float[] m_LastFullCornerHeights;
        private DateTime m_FullCornerStableSince;

        private void FillTimedStorageAndRefresh(long amount, TimedRefreshTarget target)
        {
            Require(m_Simulation.selectedSpeed == 0f, "Pause the disposable city before refreshing the filled terrain.");
            var geometry = EntityManager.GetComponentData<Geometry>(m_WasteArea);
            var area = EntityManager.GetComponentData<PrefabRef>(m_WasteArea).m_Prefab;
            int capacity = AreaUtils.CalculateStorageCapacity(geometry, EntityManager.GetComponentData<StorageAreaData>(area));
            m_TimedRefreshTarget = target;
            if (m_RatioSecondSite) m_SecondSiteFillProbes = ReadSecondSiteFillProbes();
            m_TimedBeforeFill = ReadTimedFillProbes();
            m_TimedFillPercentBefore = (int)((long)EntityManager.GetComponentData<Storage>(m_WasteArea).m_Amount * 100 / capacity);

            if (m_RatioSecondSite && !m_PerimeterCornerTrial && target == TimedRefreshTarget.Survey)
            {
                string result = World.GetExistingSystemManaged<LandfillLifecycleUISystem>().FillLandfillForDevelopment(m_Facility);
                Log($"SECOND_SITE_DEVELOPMENT_FILL {result}");
                Require(result.StartsWith("Selected landfill filled", StringComparison.Ordinal), result);
            }
            else
            {
                FillDisposableStorage(m_WasteArea, amount);
                World.GetExistingSystemManaged<LandfillClosureSystem>().RefreshFilledLotTerrain(m_WasteArea);
            }
            m_TimedFillPercentAfter = (int)((long)EntityManager.GetComponentData<Storage>(m_WasteArea).m_Amount * 100 / capacity);
            m_CheckFrame = UTime.frameCount + 12;
            m_Deadline = DateTime.UtcNow.AddSeconds(45);
            m_Step = Step.TimedTerrainRefresh;
            TimedButtonStatus = "Refreshing the filled landfill terrain.";
        }

        private float[] ReadTimedFillProbes()
        {
            var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
            Require(terrain.isCreated, "The composed landfill heights are unavailable.");
            var probes = m_RatioSecondSite ? m_SecondSiteFillProbes : TimedFillProbes;
            float[] heights = new float[probes.Length];
            for (int index = 0; index < heights.Length; index++)
                heights[index] = TerrainUtils.SampleHeight(ref terrain, AtPhysicalPoint(probes[index]));
            Require(heights.All(height => math.isfinite(height)), "A landfill height sample is unavailable.");
            return heights;
        }

        private void FinishTimedTerrainRefresh()
        {
            Require(m_Simulation.selectedSpeed == 0f && DateTime.UtcNow < m_Deadline,
                "The filled terrain did not refresh while paused.");
            float[] heights = ReadTimedFillProbes();
            float change = heights.Zip(m_TimedBeforeFill, (after, before) => math.abs(after - before)).Max();
            if (m_TimedFillPercentBefore < math.min(100, m_TimedFillPercentAfter) && change <= .02f)
            {
                m_CheckFrame = UTime.frameCount + 2;
                return;
            }
            if (FullCornerCapacity && m_TimedRefreshTarget == TimedRefreshTarget.Survey)
            {
                DateTime now = DateTime.UtcNow;
                if (m_LastFullCornerHeights == null ||
                    heights.Zip(m_LastFullCornerHeights, (a, b) => math.abs(a - b)).Max() > .001f)
                {
                    m_LastFullCornerHeights = heights;
                    m_FullCornerStableSince = now;
                }
                if ((now - m_FullCornerStableSince).TotalSeconds < 3)
                {
                    m_CheckFrame = UTime.frameCount + 10;
                    return;
                }
                Log($"FULL_CORNER_TERRAIN_SETTLED seconds={(now - m_FullCornerStableSince).TotalSeconds:F2} probes={heights.Length}");
            }

            Log($"TIMED_NATIVE_TERRAIN_REFRESH target={m_TimedRefreshTarget} oldFillPercent={m_TimedFillPercentBefore} newFillPercent={m_TimedFillPercentAfter} maxComposedChangeM={change:F5} probes={heights.Length}");
            TimedButtonStatus = "";
            if (m_TimedRefreshTarget == TimedRefreshTarget.Survey) SurveyTimedButtonTrial();
            else StartRefreshedRatioCover();
        }
    }
}
#endif
