#if LANDFILL_PREPARATION_TRIAL
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Colossal.Mathematics;
using Game.Areas;
using Game.Prefabs;
using Game.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UTime = UnityEngine.Time;

namespace LANDFILLLIFECYCLE
{
    public sealed partial class LandfillPreparationTrial
    {
        private static bool s_BlendActive, s_BlendAmbiguous;
        private static int s_BlendPatchedDraws;
        private static float2 s_BlendCenter, s_BlendExtents, s_BlendAxisX, s_BlendAxisZ;
        private static float s_BlendOriginalWidth;
        private object m_BlendHarmony;
        private MethodInfo m_BlendUnpatch, m_BlendDraw, m_BlendPrefix;
        private readonly List<RatioPatch> m_BlendPatches = new List<RatioPatch>();
        private string[] m_BlendProtected;
        private Bounds2 m_BlendBounds;
        private int m_BlendStorage;
        private bool m_BlendRestoring, m_BlendSafe;

        private bool BuildingBlendTrialRequested()
        {
            string marker = Output("test-building-exterior-blend.txt");
            return m_RatioSecondSite && File.Exists(marker) && File.ReadAllText(marker).Trim() == "inspect-and-restore";
        }

        private void StartBuildingBlendTrial()
        {
            Require(m_RatioSecondSite && m_Simulation.selectedSpeed == 0f,
                "The building blend experiment requires the paused disposable landfill.");
            var transform = EntityManager.GetComponentData<Game.Objects.Transform>(m_Facility);
            Entity prefab = EntityManager.GetComponentData<PrefabRef>(m_Facility).m_Prefab;
            var data = EntityManager.GetComponentData<BuildingData>(prefab);
            s_BlendCenter = transform.m_Position.xz;
            s_BlendExtents = (float2)data.m_LotSize * 4f;
            Require(math.all(s_BlendExtents > 0), "The facility has no surveyed building lot.");
            s_BlendAxisX = math.mul(transform.m_Rotation, new float3(1f, 0f, 0f)).xz;
            s_BlendAxisZ = math.mul(transform.m_Rotation, new float3(0f, 0f, 1f)).xz;
            float blendWidth = Game.Objects.ObjectUtils.GetTerrainSmoothingWidth(s_BlendExtents * 2f);
            float2 bounds = math.abs(s_BlendAxisX) * s_BlendExtents.x + math.abs(s_BlendAxisZ) * s_BlendExtents.y + blendWidth + 7f;
            m_BlendBounds = new Bounds2(s_BlendCenter - bounds, s_BlendCenter + bounds);
            m_TimedSections = Array.Empty<LandfillTimedSection>();
            m_BlendProtected = ReadTimedProtected();
            m_BlendStorage = EntityManager.GetComponentData<Storage>(m_WasteArea).m_Amount;
            File.WriteAllLines(Output("building-blend-protected.txt"), m_BlendProtected);
            var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
            int2 lo = PhysicalPixel(ref terrain, m_BlendBounds.min), hi = PhysicalPixel(ref terrain, m_BlendBounds.max);
            for (int z = lo.y; z <= hi.y; z += 24)
                for (int x = lo.x; x <= hi.x; x += 24)
                {
                    var first = new int2(x, z);
                    m_BlendPatches.Add(ReadRatioPatch(ref terrain, first, math.min(first + 23, hi)));
                }
            InstallBuildingBlendTrial();
            s_BlendPatchedDraws = 0;
            s_BlendAmbiguous = false;
            s_BlendActive = true;
            m_BlendRestoring = false;
            m_PhysicalTerrain.OnAreaChanged(in m_BlendBounds);
            m_CheckFrame = UTime.frameCount + 30;
            m_Deadline = DateTime.UtcNow.AddSeconds(20);
            m_Step = Step.BuildingBlendReview;
            Log($"BUILDING_BLEND_BASELINE lot={s_BlendCenter} widthM={blendWidth:F3} cells={m_BlendPatches.Sum(patch => patch.Before.Length)}");
        }

        private void InstallBuildingBlendTrial()
        {
            Type harmony = AppDomain.CurrentDomain.GetAssemblies()
                .Select(assembly => assembly.GetType("HarmonyLib.Harmony", false)).FirstOrDefault(type => type != null);
            Require(harmony != null, "This playset has no loaded patch library for the isolated terrain experiment.");
            Type harmonyMethod = harmony.Assembly.GetType("HarmonyLib.HarmonyMethod", false);
            m_BlendDraw = typeof(TerrainSystem).GetMethod("DrawHeightAdjustments", BindingFlags.Instance | BindingFlags.NonPublic);
            m_BlendPrefix = typeof(LandfillPreparationTrial).GetMethod(nameof(NarrowSelectedBuildingBlend), BindingFlags.Static | BindingFlags.NonPublic);
            m_BlendUnpatch = harmony.GetMethod("Unpatch", new[] { typeof(MethodBase), typeof(MethodInfo) });
            MethodInfo patch = harmony.GetMethods().FirstOrDefault(method => method.Name == "Patch" &&
                method.GetParameters().Length >= 2 && method.GetParameters()[0].ParameterType == typeof(MethodBase) &&
                method.GetParameters()[1].Name == "prefix");
            Require(m_BlendDraw != null && m_BlendPrefix != null && patch != null && m_BlendUnpatch != null &&
                harmonyMethod != null, "The guarded building terrain drawing hook is unavailable.");
            m_BlendHarmony = Activator.CreateInstance(harmony, "LandfillLifecycle.DisposableExteriorBlend");
            var arguments = new object[patch.GetParameters().Length];
            arguments[0] = m_BlendDraw;
            arguments[1] = Activator.CreateInstance(harmonyMethod, m_BlendPrefix);
            patch.Invoke(m_BlendHarmony, arguments);
        }

        private static void NarrowSelectedBuildingBlend(ref NativeArray<TerrainSystem.BuildingLotDraw> lots)
        {
            if (!s_BlendActive || !lots.IsCreated) return;
            int match = -1;
            for (int i = 0; i < lots.Length; i++)
            {
                var lot = lots[i];
                if (math.distancesq(lot.m_Position.xz, s_BlendCenter) > .001f ||
                    math.distancesq(lot.m_Size, s_BlendExtents) > .001f ||
                    math.distancesq(lot.m_AxisX.xz, s_BlendAxisX) > .001f ||
                    math.distancesq(lot.m_AxisZ.xz, s_BlendAxisZ) > .001f) continue;
                if (match != -1)
                {
                    s_BlendAmbiguous = true;
                    return;
                }
                match = i;
            }
            if (match < 0) return;
            var selected = lots[match];
            s_BlendOriginalWidth = selected.m_SmoothingWidth;
            selected.m_SmoothingWidth = .125f;
            lots[match] = selected;
            s_BlendPatchedDraws++;
        }

        private void AdvanceBuildingBlendTrial()
        {
            Require(m_Simulation.selectedSpeed == 0f && DateTime.UtcNow < m_Deadline,
                "The building blend experiment must remain paused and complete within its verification window.");
            bool protectedMatch = m_BlendProtected.SequenceEqual(ReadTimedProtected()) &&
                m_BlendStorage == EntityManager.GetComponentData<Storage>(m_WasteArea).m_Amount;
            var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
            var changes = new List<string> { "x,z,buildingPad,before,observed,delta" };
            float maxPad = 0f, maxOutside = 0f;
            foreach (var patch in m_BlendPatches)
            {
                SelectRatioPatch(patch);
                Require(ReadPhysicalRaw().SequenceEqual(patch.Before), "The base raster changed during the blend experiment.");
                var heights = ReadPhysicalHeights(ref terrain);
                for (int i = 0; i < heights.Length; i++)
                {
                    float difference = heights[i] - patch.ComposedBefore[i];
                    if (math.abs(difference) < .03f) continue;
                    float2 point = RatioPatchPoint(ref terrain, patch, i);
                    float2 offset = point - s_BlendCenter;
                    bool pad = math.abs(math.dot(offset, s_BlendAxisX)) < s_BlendExtents.x - .5f &&
                        math.abs(math.dot(offset, s_BlendAxisZ)) < s_BlendExtents.y - .5f;
                    if (pad) maxPad = math.max(maxPad, math.abs(difference));
                    else maxOutside = math.max(maxOutside, math.abs(difference));
                    changes.Add(FormattableString.Invariant($"{point.x:R},{point.y:R},{pad},{patch.ComposedBefore[i]:F4},{heights[i]:F4},{difference:F4}"));
                }
            }
            if (!m_BlendRestoring)
            {
                File.WriteAllLines(Output("building-blend-narrowed.csv"), changes);
                m_BlendSafe = !s_BlendAmbiguous && s_BlendPatchedDraws > 0 && maxOutside >= .03f && maxPad < .03f && protectedMatch;
                Log($"BUILDING_BLEND_NARROWED draws={s_BlendPatchedDraws} originalWidthM={s_BlendOriginalWidth:F3} ambiguous={s_BlendAmbiguous} maxPadDeltaM={maxPad:F3} maxExteriorDeltaM={maxOutside:F3} protectedExact={protectedMatch}");
                RestoreBuildingBlendTrial();
                m_BlendRestoring = true;
                m_CheckFrame = UTime.frameCount + 30;
                m_Deadline = DateTime.UtcNow.AddSeconds(20);
                return;
            }
            if (maxPad >= .03f || maxOutside >= .03f || !protectedMatch)
            {
                File.WriteAllLines(Output("building-blend-restore-discrepancies.csv"), changes);
                m_CheckFrame = UTime.frameCount + 10;
                return;
            }
            Log($"BUILDING_BLEND_RESTORED protectedExact=True baseExact=True exteriorOnly={m_BlendSafe}");
            Finish(m_BlendSafe ? "BUILDING_BLEND_TRIAL_PASSED" : "BUILDING_BLEND_TRIAL_NOT_SUITABLE");
        }

        private void RestoreBuildingBlendTrial()
        {
            s_BlendActive = false;
            try
            {
                if (m_BlendHarmony != null)
                    m_BlendUnpatch.Invoke(m_BlendHarmony, new object[] { m_BlendDraw, m_BlendPrefix });
            }
            catch (Exception error) { Log($"BUILDING_BLEND_UNPATCH_ERROR {error}"); }
            finally
            {
                m_BlendHarmony = null;
                m_PhysicalTerrain.OnAreaChanged(in m_BlendBounds);
            }
        }
    }
}
#endif
