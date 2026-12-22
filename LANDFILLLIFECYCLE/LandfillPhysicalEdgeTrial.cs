#if LANDFILL_PREPARATION_TRIAL
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Colossal.Mathematics;
using Colossal.Serialization.Entities;
using Game.Areas;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Simulation;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UTime = UnityEngine.Time;

namespace LANDFILLLIFECYCLE
{
    public struct LandfillPhysicalEdgeRecord : IComponentData, ISerializable
    {
        internal float2 Rim, Outward, FenceStart, FenceEnd;
        internal int2 PatchMin, PatchSize;
        internal int Edge;

        public void Serialize<T>(T writer) where T : IWriter
        {
            writer.Write(Rim);
            writer.Write(Outward);
            writer.Write(FenceStart);
            writer.Write(FenceEnd);
            writer.Write(PatchMin);
            writer.Write(PatchSize);
            writer.Write(Edge);
        }

        public void Deserialize<T>(T reader) where T : IReader
        {
            reader.Read(out Rim);
            reader.Read(out Outward);
            reader.Read(out FenceStart);
            reader.Read(out FenceEnd);
            reader.Read(out PatchMin);
            reader.Read(out PatchSize);
            reader.Read(out Edge);
        }
    }

    public sealed partial class LandfillPreparationTrial
    {
        private const string PhysicalSaveName = "South MountainT - Edge 9 Physical Grade Trial";
        private const string PhysicalSurfacePrefab = "Landfill Surface 01";
        private const float PhysicalHalfWidth = 5.25f;
        private const float PhysicalRun = 13f;
        private bool m_Physical, m_PhysicalReload, m_PhysicalWritten, m_PhysicalRefreshed;
        private LandfillPhysicalEdgeRecord m_PhysicalRecord;
        private TerrainSystem m_PhysicalTerrain;
        private WaterSystem m_PhysicalWater;
        private Texture2D m_PhysicalPatch;
        private ushort[] m_PhysicalRawBefore, m_PhysicalRawAfter;
        private float[] m_PhysicalHeightsBefore;
        private string[] m_PhysicalProtected;
        private int m_PhysicalFenceMarks;

        private void StartPhysicalEdge()
        {
            Require(m_Simulation.selectedSpeed == 0f, "The city must be paused for the physical grading trial.");
            m_PhysicalTerrain = World.GetExistingSystemManaged<TerrainSystem>();
            m_PhysicalWater = World.GetExistingSystemManaged<WaterSystem>();
            var prefabs = World.GetExistingSystemManaged<PrefabSystem>();
            if (prefabs.TryGetPrefab(new PrefabID(nameof(SurfacePrefab), PhysicalSurfacePrefab), out var surface) &&
                surface is SurfacePrefab)
            {
                surface.TryGet(out UIObject ui);
                Log($"PHYSICAL_SURFACE_PREFAB name={surface.name} type={surface.GetType().Name} hasUiObject={ui != null} uiGroup={ui?.m_Group?.name ?? "none"} debugOnly={ui?.m_IsDebugObject ?? false}");
            }
            else Log($"PHYSICAL_SURFACE_PREFAB name={PhysicalSurfacePrefab} found=False");
            World.GetExistingSystemManaged<LandfillSurfacePrototype>().ReadGradingPolygon(m_Facility, out m_WasteArea);
            Require(EntityManager.Exists(m_WasteArea) && EntityManager.HasComponent<Game.Areas.Terrain>(m_WasteArea),
                "The guarded landfill lot is missing its native terrain.");
            if (m_PhysicalReload)
            {
                Require(EntityManager.HasComponent<LandfillPhysicalEdgeRecord>(m_Facility), "The saved physical plan is missing.");
                m_PhysicalRecord = EntityManager.GetComponentData<LandfillPhysicalEdgeRecord>(m_Facility);
                if (m_ShoulderTrial)
                {
                    StartShoulderSurface();
                    return;
                }
                if (m_FenceReplacement)
                {
                    StartFenceReplacement();
                    return;
                }
                ClearPhysicalFence();
                FocusWasteRibbon(BuildWasteRibbon(m_PhysicalRecord.Rim, m_PhysicalRecord.Outward,
                    PhysicalHalfWidth, PhysicalRun, PhysicalRun, false).Center);
                m_CheckFrame = UTime.frameCount + 120;
                m_Step = Step.PhysicalReload;
                return;
            }

            Require(!EntityManager.HasComponent<LandfillPhysicalEdgeRecord>(m_Facility), "The input already contains a physical trial.");
            Require(m_Preparation.QueuePhysicalPlatSurvey(m_Facility, m_WasteArea),
                "The guarded trial could not survey the live landfill outline.");
            m_Deadline = DateTime.UtcNow.AddSeconds(45);
            m_Step = Step.PhysicalSurvey;
        }

        private void PlanPhysicalEdge()
        {
            Require(DateTime.UtcNow < m_Deadline && m_Simulation.selectedSpeed == 0f, "The guarded plat survey timed out or simulation resumed.");
            if (m_Preparation.PlatSurveyProgress > 0) return;
            Require(m_Preparation.PlatSurveyMessage(m_Facility).StartsWith("Plat survey complete", StringComparison.Ordinal),
                m_Preparation.PlatSurveyMessage(m_Facility));

            var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
            Require(terrain.isCreated && math.all(terrain.resolution.xz > 2) && terrain.scale.y > 0f, "Native terrain is unavailable.");
            var water = m_PhysicalWater.GetSurfaceData(out var waterReady);
            waterReady.Complete();
            Require(water.isCreated && water.hasDepths, "Water coverage is unavailable.");
            var nodes = EntityManager.GetBuffer<Game.Areas.Node>(m_WasteArea, true);
            var triangles = EntityManager.GetBuffer<Triangle>(m_WasteArea, true);
            float winding = 0f;
            for (int i = 0; i < nodes.Length; i++)
            {
                float2 a = nodes[i].m_Position.xz, b = nodes[(i + 1) % nodes.Length].m_Position.xz;
                winding += a.x * b.y - a.y * b.x;
            }

            // The initial search is restricted to the edge seen in the earlier SouthMountainT preview.
            var anchor = new float2(-45.1285f, -1719.039f);
            int edge = -1;
            float nearest = 3f, station = 0f;
            for (int i = 0; i < nodes.Length; i++)
            {
                float2 a = nodes[i].m_Position.xz, delta = nodes[(i + 1) % nodes.Length].m_Position.xz - a;
                if (math.lengthsq(delta) < 1f) continue;
                float t = math.saturate(math.dot(anchor - a, delta) / math.lengthsq(delta));
                float distance = math.distance(anchor, a + delta * t);
                if (distance >= nearest) continue;
                (edge, nearest, station) = (i, distance, t * math.length(delta));
            }
            Require(edge >= 0, "The previously measured Edge 9 crossing did not match this outline.");
            float2 start = nodes[edge].m_Position.xz, end = nodes[(edge + 1) % nodes.Length].m_Position.xz;
            float length = math.distance(start, end);
            float2 along = (end - start) / length;
            float2 outward = new float2(along.y, -along.x) * (winding < 0f ? -1f : 1f);
            var rejected = new HashSet<string>();
            for (int step = 0; step <= 24; step++)
            {
                float distance = station + (step == 0 ? 0 : (step + 1) / 2 * (step % 2 == 0 ? 6 : -6));
                if (distance < 9f || distance > length - 9f) continue;
                float2 rim = start + along * distance;
                if (!m_Preparation.PhysicalTrialStripClear(m_Facility, rim, along, outward, PhysicalHalfWidth + 1f,
                    PhysicalRun + 1f, out string obstacle))
                {
                    rejected.Add(string.IsNullOrEmpty(obstacle) ? "Incomplete survey" : obstacle);
                    continue;
                }
                int2 cut = PhysicalPixel(ref terrain, rim - outward * 9f);
                int2 fillNear = PhysicalPixel(ref terrain, rim + outward * 5f);
                int2 fillFar = PhysicalPixel(ref terrain, rim + outward * 9f);
                if (fillNear.Equals(fillFar)) continue;
                if (!AreaUtils.IntersectArea(AtPhysicalPoint(PhysicalWorld(ref terrain, cut)), .05f, nodes, triangles) ||
                    AreaUtils.IntersectArea(AtPhysicalPoint(PhysicalWorld(ref terrain, fillNear)), .05f, nodes, triangles) ||
                    AreaUtils.IntersectArea(AtPhysicalPoint(PhysicalWorld(ref terrain, fillFar)), .05f, nodes, triangles)) continue;
                if (!PhysicalRibbonDry(ref water, rim, along, outward)) continue;
                if (!FindPhysicalFenceAt(rim, out float2 fenceStart, out float2 fenceEnd)) continue;
                int2 min = math.min(cut, math.min(fillNear, fillFar)) - 2;
                int2 max = math.max(cut, math.max(fillNear, fillFar)) + 2;
                var record = new LandfillPhysicalEdgeRecord { Rim = rim, Outward = outward, FenceStart = fenceStart, FenceEnd = fenceEnd,
                    PatchMin = min, PatchSize = max - min + 1, Edge = edge };
                Require(math.all(min > 0) && math.all(max < terrain.resolution.xz - 1) &&
                    math.all(record.PatchSize <= 24), "The physical edit exceeds the bounded terrain patch.");
                m_PhysicalRecord = record;
                m_PhysicalProtected = ReadPhysicalProtected();
                m_PhysicalRawBefore = ReadPhysicalRaw();
                m_PhysicalHeightsBefore = ReadPhysicalHeights(ref terrain);
                m_PhysicalRawAfter = (ushort[])m_PhysicalRawBefore.Clone();
                int nearRise = (int)math.round(.45f * terrain.scale.y), farRise = (int)math.round(.25f * terrain.scale.y);
                ChangePhysicalPixel(cut, -(nearRise + farRise));
                ChangePhysicalPixel(fillNear, nearRise);
                ChangePhysicalPixel(fillFar, farRise);
                File.WriteAllLines(Output("protected-before.txt"), m_PhysicalProtected);
                Log($"PHYSICAL_PLAN edge={edge + 1} station={distance:F2} rim={rim} cut={PhysicalWorld(ref terrain, cut)} fillNear={PhysicalWorld(ref terrain, fillNear)} fillFar={PhysicalWorld(ref terrain, fillFar)} balancedM3={(nearRise + farRise) / (terrain.scale.x * terrain.scale.y * terrain.scale.z):F4}");
                Log($"PHYSICAL_FENCE_SCOPE start={fenceStart} end={fenceEnd} nativeLaneLength={math.distance(fenceStart, fenceEnd):F2}m");
                Require(ClearPhysicalFence() == 1, "Exactly one verified stock segment must be present before the trial.");
                m_CheckFrame = UTime.frameCount + 75;
                m_Step = Step.PhysicalFence;
                return;
            }
            throw new InvalidOperationException("No protected-clear Edge 9 ribbon was found. Survey conflicts: " + string.Join(", ", rejected));
        }

        private static bool PhysicalRibbonDry(ref WaterSurfaceData<Game.Simulation.SurfaceWater> water, float2 rim, float2 along, float2 outward)
        {
            for (int run = -12; run <= 12; run += 3)
            for (int width = -5; width <= 5; width += 5)
                if (WaterUtils.SampleDepth(ref water, AtPhysicalPoint(rim + run * outward + width * along)) > .05f) return false;
            return true;
        }

        private bool FindPhysicalFenceAt(float2 rim, out float2 start, out float2 end)
        {
            start = end = default;
            int matches = 0;
            foreach (var lane in EntityManager.GetBuffer<Game.Net.SubLane>(m_WasteArea, true))
            {
                Entity entity = lane.m_SubLane;
                if (!TryPhysicalFence(entity, out var curve)) continue;
                float distance = float.MaxValue;
                for (int i = 0; i <= 96; i++)
                    distance = math.min(distance, math.distance(rim, MathUtils.Position(curve.m_Bezier, i / 96f).xz));
                if (distance > 2.2f) continue;
                (start, end) = (curve.m_Bezier.a.xz, curve.m_Bezier.d.xz);
                matches++;
            }
            return matches == 1;
        }

        private bool TryPhysicalFence(Entity entity, out Curve curve) => TryPhysicalFence(entity, m_WasteArea, out curve);

        private bool TryPhysicalFence(Entity entity, Entity owner, out Curve curve)
        {
            curve = default;
            if (!EntityManager.Exists(entity) || EntityManager.HasComponent<Deleted>(entity) || EntityManager.HasComponent<Owner>(entity) == false ||
                EntityManager.GetComponentData<Owner>(entity).m_Owner != owner ||
                !EntityManager.HasComponent<Game.Net.SecondaryLane>(entity) || !EntityManager.HasComponent<AreaLane>(entity) ||
                EntityManager.HasComponent<Game.Net.ConnectionLane>(entity) || !EntityManager.HasComponent<Game.Net.UtilityLane>(entity) ||
                !EntityManager.HasComponent<Curve>(entity) || !EntityManager.HasComponent<PrefabRef>(entity)) return false;
            Entity prefab = EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab;
            Entity lot = EntityManager.GetComponentData<PrefabRef>(m_WasteArea).m_Prefab;
            if (!EntityManager.HasComponent<EnclosedAreaData>(lot) ||
                EntityManager.GetComponentData<EnclosedAreaData>(lot).m_BorderLanePrefab != prefab ||
                !EntityManager.HasComponent<UtilityLaneData>(prefab) ||
                EntityManager.GetComponentData<UtilityLaneData>(prefab).m_UtilityTypes != UtilityTypes.Fence) return false;
            curve = EntityManager.GetComponentData<Curve>(entity);
            return true;
        }

        private bool IsPhysicalTarget(Curve curve)
        {
            float2 a = curve.m_Bezier.a.xz, b = curve.m_Bezier.d.xz;
            float2 start = m_PhysicalRecord.FenceStart, end = m_PhysicalRecord.FenceEnd;
            return math.distance(a, start) <= .15f && math.distance(b, end) <= .15f ||
                math.distance(a, end) <= .15f && math.distance(b, start) <= .15f;
        }

        private int ClearPhysicalFence()
        {
            Entity match = Entity.Null;
            foreach (var lane in EntityManager.GetBuffer<Game.Net.SubLane>(m_WasteArea, true))
            {
                if (!TryPhysicalFence(lane.m_SubLane, out var curve) || !IsPhysicalTarget(curve)) continue;
                Require(match == Entity.Null, "The stock fence fingerprint is ambiguous.");
                match = lane.m_SubLane;
            }
            if (match == Entity.Null) return 0;
            EntityManager.AddComponent<Deleted>(match);
            Log($"PHYSICAL_FENCE_CLEAR count={++m_PhysicalFenceMarks} entity={match}");
            return 1;
        }

        private void ApplyPhysicalTerrain()
        {
            Require(m_Simulation.selectedSpeed == 0f && ReadPhysicalRaw().SequenceEqual(m_PhysicalRawBefore) &&
                ReadPhysicalProtected().SequenceEqual(m_PhysicalProtected), "Protected state changed before applying terrain.");
            Require(ClearPhysicalFence() == 0, "The native fence was recreated before the terrain write.");
            m_PhysicalWritten = true;
            WritePhysicalTerrain(m_PhysicalRawAfter);
            FocusWasteRibbon(AtPhysicalPoint(m_PhysicalRecord.Rim));
            m_CheckFrame = UTime.frameCount + 100;
            m_Step = Step.PhysicalVerify;
        }

        private void VerifyPhysicalApply()
        {
            Require(m_Simulation.selectedSpeed == 0f, "Simulation left pause during physical verification.");
            var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
            float[] heights = ReadPhysicalHeights(ref terrain);
            Require(ReadPhysicalRaw().SequenceEqual(m_PhysicalRawAfter), "Native base terrain did not hold its assigned heights.");
            double cut = 0, fill = 0;
            double cellArea = 1d / (terrain.scale.x * terrain.scale.z);
            for (int i = 0; i < heights.Length; i++)
            {
                float delta = heights[i] - m_PhysicalHeightsBefore[i];
                float expected = (m_PhysicalRawAfter[i] - m_PhysicalRawBefore[i]) / terrain.scale.y;
                Require(math.abs(delta - expected) < .02f, "The landfill's composed terrain did not hold the balanced grade.");
                cut += math.max(-delta, 0f) * cellArea;
                fill += math.max(delta, 0f) * cellArea;
            }
            Require(cut > 0d && fill > 0d && Math.Abs(cut - fill) < .05d, "Composed cut and fill did not balance.");
            if (!m_PhysicalRefreshed)
            {
                m_PhysicalRefreshed = true;
                if (!EntityManager.HasComponent<Updated>(m_WasteArea)) EntityManager.AddComponent<Updated>(m_WasteArea);
                Log($"PHYSICAL_NATIVE_REFRESH requested=True cutM3={cut:F4} fillM3={fill:F4}");
                m_CheckFrame = UTime.frameCount + 90;
                return;
            }
            if (ClearPhysicalFence() != 0)
            {
                Require(m_PhysicalFenceMarks <= 4, "The stock fence kept regenerating during the trial.");
                m_CheckFrame = UTime.frameCount + 90;
                return;
            }
            Require(ReadPhysicalProtected().SequenceEqual(m_PhysicalProtected), "Storage, boundary, an access lane or another fence changed.");
            VerifyPhysicalFenceAbsent();
            var ribbon = BuildWasteRibbon(m_PhysicalRecord.Rim, m_PhysicalRecord.Outward,
                PhysicalHalfWidth, PhysicalRun, PhysicalRun, false);
            FocusWasteRibbon(ribbon.Center);
            EntityManager.AddComponentData(m_Facility, m_PhysicalRecord);
            File.WriteAllBytes(Output("physical-base-after.bin"), PhysicalBytes(m_PhysicalRawAfter));
            File.WriteAllLines(Output("physical-composed-after.txt"), heights.Select(height => height.ToString("R", CultureInfo.InvariantCulture)));
            Log($"PHYSICAL_APPLIED cutM3={cut:F4} fillM3={fill:F4} meshTriangles={ribbon.Triangles} outsideSamples={ribbon.Outside} texture={ribbon.Albedo} fenceMarks={m_PhysicalFenceMarks} protectedExact=True");
            SaveCopy();
        }

        private void VerifyPhysicalReload()
        {
            Require(m_Simulation.selectedSpeed == 0f, "Simulation left pause during reload verification.");
            if (ClearPhysicalFence() != 0)
            {
                Require(m_PhysicalFenceMarks <= 4, "The stock fence repeatedly regenerated during reload.");
                m_CheckFrame = UTime.frameCount + 75;
                return;
            }
            var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
            float[] heights = ReadPhysicalHeights(ref terrain);
            float[] expected = File.ReadAllLines(Output("physical-composed-after.txt"))
                .Select(value => float.Parse(value, CultureInfo.InvariantCulture)).ToArray();
            Require(PhysicalBytes(ReadPhysicalRaw()).SequenceEqual(File.ReadAllBytes(Output("physical-base-after.bin"))) &&
                heights.Length == expected.Length && heights.Zip(expected, (a, b) => math.abs(a - b)).Max() < .001f,
                "Native base or composed terrain differs from the saved physical edit.");
            Require(ReadPhysicalProtected().SequenceEqual(File.ReadAllLines(Output("protected-before.txt"))),
                "Storage, boundary, an access lane or another fence differs after reload.");
            VerifyPhysicalFenceAbsent();
            Require(m_WasteObject != null && m_WasteObject.GetComponent<MeshRenderer>().isVisible, "The recorded waste surface was not visible after reload.");
            Log($"PHYSICAL_RELOAD_VERIFIED baseExact=True composedExact=True ownedFenceCleared=True fenceMarks={m_PhysicalFenceMarks} wasteSurfaceVisible=True protectedExact=True");
            Finish("PHYSICAL_RELOAD_COMPLETE");
        }

        private void VerifyPhysicalFenceAbsent()
        {
            foreach (var lane in EntityManager.GetBuffer<Game.Net.SubLane>(m_WasteArea, true))
                Require(!TryPhysicalFence(lane.m_SubLane, out var curve) || !IsPhysicalTarget(curve),
                    "The selected stock fence is still present.");
        }

        private string[] ReadPhysicalProtected(bool includeCuts = false)
        {
            var result = new List<string>();
            var prefabs = World.GetExistingSystemManaged<PrefabSystem>();
            var geo = EntityManager.GetComponentData<Geometry>(m_WasteArea);
            var storage = EntityManager.GetComponentData<Storage>(m_WasteArea);
            Entity prefab = EntityManager.GetComponentData<PrefabRef>(m_WasteArea).m_Prefab;
            int capacity = AreaUtils.CalculateStorageCapacity(geo, EntityManager.GetComponentData<StorageAreaData>(prefab));
            result.Add(FormattableString.Invariant($"storage={storage.m_Amount} capacity={capacity} area={geo.m_SurfaceArea:R}"));
            foreach (var node in EntityManager.GetBuffer<Game.Areas.Node>(m_WasteArea, true))
                result.Add(FormattableString.Invariant($"node={node.m_Position.x:R},{node.m_Position.z:R}"));
            var lanes = new List<string>();
            foreach (var item in EntityManager.GetBuffer<Game.Net.SubLane>(m_WasteArea, true))
            {
                Entity lane = item.m_SubLane;
                if (!EntityManager.Exists(lane) || EntityManager.HasComponent<Deleted>(lane)) continue;
                if (m_FenceReplacement && EntityManager.HasComponent<LandfillFenceTrialPiece>(lane)) continue;
                if (TryPhysicalFence(lane, out var candidate) && IsPhysicalTarget(candidate)) continue;
                var curve = EntityManager.GetComponentData<Curve>(lane).m_Bezier;
                string name = prefabs.GetPrefab<PrefabBase>(EntityManager.GetComponentData<PrefabRef>(lane)).name;
                lanes.Add($"{name}|{item.m_PathMethods}|{PhysicalVector(curve.a)}|{PhysicalVector(curve.b)}|{PhysicalVector(curve.c)}|{PhysicalVector(curve.d)}");
                if (includeCuts && EntityManager.HasBuffer<CutRange>(lane))
                    foreach (var cut in EntityManager.GetBuffer<CutRange>(lane, true))
                        lanes.Add(FormattableString.Invariant($"cut={name}|{PhysicalVector(curve.a)}|{cut.m_CurveDelta.min:R}|{cut.m_CurveDelta.max:R}"));
            }
            result.AddRange(lanes.OrderBy(value => value, StringComparer.Ordinal));
            return result.ToArray();
        }

        private static string PhysicalVector(float3 point) => FormattableString.Invariant($"{point.x:R},{point.y:R},{point.z:R}");
        private static float3 AtPhysicalPoint(float2 point) => new float3(point.x, 0f, point.y);
        private static float2 PhysicalWorld(ref TerrainHeightData terrain, float2 pixel) => pixel / terrain.scale.xz - terrain.offset.xz;
        private static int2 PhysicalPixel(ref TerrainHeightData terrain, float2 point) =>
            (int2)math.round(TerrainUtils.ToHeightmapSpace(ref terrain, AtPhysicalPoint(point)).xz);

        private void ChangePhysicalPixel(int2 pixel, int delta)
        {
            int2 relative = pixel - m_PhysicalRecord.PatchMin;
            int index = relative.y * m_PhysicalRecord.PatchSize.x + relative.x;
            int height = m_PhysicalRawAfter[index] + delta;
            Require(height >= 0 && height <= ushort.MaxValue, "The planned height would overflow the native terrain encoding.");
            m_PhysicalRawAfter[index] = (ushort)height;
        }

        private ushort[] ReadPhysicalRaw()
        {
            var texture = m_PhysicalTerrain.heightmap;
            int2 min = m_PhysicalRecord.PatchMin, size = m_PhysicalRecord.PatchSize;
            Require(math.all(size > 0) && math.all(size <= 24) &&
                SystemInfo.supportsAsyncGPUReadback && texture.graphicsFormat == GraphicsFormat.R16_UNorm,
                "Native terrain readback is unavailable for the requested patch.");
            var request = AsyncGPUReadback.Request(texture, 0, min.x, size.x, min.y, size.y, 0, 1);
            var wait = System.Diagnostics.Stopwatch.StartNew();
            request.WaitForCompletion();
            if (wait.Elapsed.TotalMilliseconds >= 33)
                Log($"PHYSICAL_HEIGHT_READBACK waitMs={wait.Elapsed.TotalMilliseconds:F1} cells={size.x * size.y}");
            Require(!request.hasError && request.GetData<ushort>().Length == size.x * size.y, "The bounded terrain readback failed.");
            return request.GetData<ushort>().ToArray();
        }

        private float[] ReadPhysicalHeights(ref TerrainHeightData terrain)
        {
            int2 min = m_PhysicalRecord.PatchMin, size = m_PhysicalRecord.PatchSize;
            var heights = new float[size.x * size.y];
            for (int i = 0; i < heights.Length; i++)
            {
                float2 point = PhysicalWorld(ref terrain, min + new int2(i % size.x, i / size.x));
                heights[i] = TerrainUtils.SampleHeight(ref terrain, AtPhysicalPoint(point));
                Require(math.isfinite(heights[i]), "The composed ground height is unavailable.");
            }
            return heights;
        }

        private static byte[] PhysicalBytes(ushort[] data)
        {
            var bytes = new byte[data.Length * sizeof(ushort)];
            Buffer.BlockCopy(data, 0, bytes, 0, bytes.Length);
            return bytes;
        }

        private void WritePhysicalTerrain(ushort[] data)
        {
            Require((SystemInfo.copyTextureSupport & CopyTextureSupport.TextureToRT) != 0, "Bounded terrain copying is unavailable.");
            int2 min = m_PhysicalRecord.PatchMin, size = m_PhysicalRecord.PatchSize;
            var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
            var bounds = new Bounds2(PhysicalWorld(ref terrain, (float2)min - .5f), PhysicalWorld(ref terrain, (float2)(min + size) - .5f));
            if (m_PhysicalPatch != null) UnityEngine.Object.Destroy(m_PhysicalPatch);
            m_PhysicalPatch = new Texture2D(size.x, size.y, GraphicsFormat.R16_UNorm, TextureCreationFlags.None);
            m_PhysicalPatch.SetPixelData(data, 0);
            m_PhysicalPatch.Apply(false, false);
            m_PhysicalWater.TerrainWillChangeFromBrush(bounds);
            Graphics.CopyTexture(m_PhysicalPatch, 0, 0, 0, 0, size.x, size.y, m_PhysicalTerrain.heightmap, 0, 0, min.x, min.y);
            m_PhysicalTerrain.OnAreaChanged(in bounds);
            m_PhysicalTerrain.UpdateMinMax(default, bounds);
        }

        private void RollbackPhysical()
        {
            try
            {
                if (m_PhysicalWritten) WritePhysicalTerrain(m_PhysicalRawBefore);
                if (m_PhysicalFenceMarks > 0 && EntityManager.Exists(m_WasteArea) && !EntityManager.HasComponent<Updated>(m_WasteArea))
                    EntityManager.AddComponent<Updated>(m_WasteArea);
                ClearWasteSurface();
            }
            catch (Exception error) { Log($"PHYSICAL_ROLLBACK_ERROR {error}"); }
        }
    }
}
#endif
