#if LANDFILL_PREPARATION_TRIAL
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Game.Areas;
using Game.Common;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UTime = UnityEngine.Time;

namespace LANDFILLLIFECYCLE
{
    public sealed partial class LandfillPreparationTrial
    {
        private bool m_CornerEnlarge, m_LargerLotApplied;
        private float m_LargerLotOldArea;
        private long m_LargerLotOldCapacity;
        private float2[] m_LargerLotOutline;
        private string[] m_LargerLotAccess;
        private float2[] m_LargerLotAnchors;
        private float2 m_LargerLotAccessStart, m_LargerLotAccessEnd, m_LargerLotAccessOutward;
        private bool m_LargerLotAccessFenced;
        private string[] m_LargerLotCandidates;
        private int m_LargerLotCandidate;
        private float m_LargerLotOldReach;
        private float m_LargerLotNewReach;
        private List<(ErrorType Type, Entity Target, float2 Position)> m_OriginalLotVerdicts;

        private void StartLargerCornerLot()
        {
            Require(!m_Preparation.HasGradingDraft(m_Facility) &&
                !EntityManager.HasComponent<LandfillTimedPreparation>(m_Facility),
                "The disposable resize must start on an ungraded landfill.");
            var oldNodes = EntityManager.GetBuffer<Node>(m_WasteArea, true);
            m_LargerLotCandidates = Directory.GetFiles(m_Directory, "enlarged-outline-*.txt").OrderBy(path => path).ToArray();
            Require(m_LargerLotCandidates.Length > 0, "No screened larger-lot outlines were supplied.");
            m_LargerLotCandidate = -1; // First preview the exact old geometry for comparison.
            m_TimedSections = Array.Empty<LandfillTimedSection>();
            m_LargerLotAccess = ReadTimedProtected().Where(row => row.StartsWith("Connection Lane|", StringComparison.Ordinal)).ToArray();
            var originalNodes = EntityManager.GetBuffer<Node>(m_WasteArea, true).AsNativeArray().ToArray();
            m_LargerLotAccessStart = originalNodes[0].m_Position.xz;
            m_LargerLotAccessEnd = originalNodes[1].m_Position.xz;
            float2 along = math.normalizesafe(m_LargerLotAccessEnd - m_LargerLotAccessStart);
            float winding = 0f;
            for (int i = 0; i < originalNodes.Length; i++)
            {
                float2 a = originalNodes[i].m_Position.xz, b = originalNodes[(i + 1) % originalNodes.Length].m_Position.xz;
                winding += a.x * b.y - a.y * b.x;
            }
            m_LargerLotAccessOutward = new float2(along.y, -along.x) * math.sign(winding);
            m_LargerLotAnchors = ReadLargerLotRoadAnchors(out m_LargerLotAccessFenced);
            m_LargerLotOldArea = EntityManager.GetComponentData<Geometry>(m_WasteArea).m_SurfaceArea;
            Require(World.GetExistingSystemManaged<LandfillClosureSystem>().TryReadStorage(m_Facility, out _, out m_LargerLotOldCapacity),
                "The starting lot capacity is unavailable.");
            m_ShoulderTools = World.GetExistingSystemManaged<ToolSystem>();
            m_ShoulderTool = World.GetOrCreateSystemManaged<LandfillSurfaceTool>();
            Require(m_Simulation.selectedSpeed == 0f && m_ShoulderTools.activeTool == World.GetExistingSystemManaged<DefaultToolSystem>(),
                "The disposable lot resize needs the paused default tool.");
            m_ShoulderTools.selected = Entity.Null;
            m_ShoulderTools.activeTool = m_ShoulderTool;
            m_Deadline = DateTime.UtcNow.AddSeconds(60);
            m_CheckFrame = UTime.frameCount + 12;
            m_Step = Step.LargerLotEmit;
            Log($"LARGER_LOT_WAITING facility={m_Facility} area={m_WasteArea} speed={m_Simulation.selectedSpeed}");
        }

        private void EmitLargerCornerLot()
        {
            Require(m_ShoulderTools.activeTool == m_ShoulderTool && m_Simulation.selectedSpeed == 0f,
                $"The disposable resize lost its paused tool state. Tool {m_ShoulderTools.activeTool?.toolID}, speed {m_Simulation.selectedSpeed}.");
            var surface = World.GetExistingSystemManaged<LandfillSurfacePrototype>();
            bool definitionsReady = surface.NoCompetingTimedDefinitions(Entity.Null, allowActiveSelections: false);
            using var pending = GetEntityQuery(ComponentType.ReadOnly<Temp>(), ComponentType.Exclude<Deleted>()).ToComponentDataArray<Temp>(Allocator.Temp);
            Require(DateTime.UtcNow < m_Deadline,
                $"The disposable resize did not clear earlier tool previews. Definitions ready {definitionsReady}, pending flags {string.Join(",", pending.ToArray().Select(item => item.m_Flags))}.");
            if (!definitionsReady || pending.Length != 0)
            {
                const TempFlags selection = TempFlags.Select | TempFlags.SubDetail | TempFlags.Parent | TempFlags.Essential | TempFlags.Hidden | TempFlags.IsLast;
                if (surface.NoCompetingTimedDefinitions(Entity.Null, allowActiveSelections: true) &&
                    pending.ToArray().All(item => item.m_Original != Entity.Null && (item.m_Flags & ~selection) == 0))
                    m_ShoulderTool.Next = ApplyMode.Clear;
                return;
            }
            var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
            var nodes = EntityManager.GetBuffer<Node>(m_WasteArea, true).AsNativeArray().ToArray();
            bool baseline = m_LargerLotCandidate < 0;
            m_LargerLotOutline = baseline ? nodes.Select(node => node.m_Position.xz).ToArray() :
                File.ReadAllLines(m_LargerLotCandidates[m_LargerLotCandidate]).Select(line =>
            {
                string[] parts = line.Split(',');
                Require(parts.Length == 2, "A recorded enlargement node is invalid.");
                return new float2(float.Parse(parts[0], CultureInfo.InvariantCulture), float.Parse(parts[1], CultureInfo.InvariantCulture));
            }).ToArray();
            bool perimeterQuad = !baseline && m_PerimeterCornerTrial && nodes.Length == 4 && m_LargerLotOutline.Length == 4;
            Require((baseline || perimeterQuad || m_LargerLotOutline.Length > nodes.Length && m_LargerLotOutline.Length <= nodes.Length + 6) &&
                math.distance(m_LargerLotOutline[0], nodes[0].m_Position.xz) < .03f &&
                math.distance(m_LargerLotOutline[1], nodes[1].m_Position.xz) < .03f,
                "The enlargement must keep the original access edge.");
            var oldCache = EntityManager.HasBuffer<LocalNodeCache>(m_WasteArea)
                ? EntityManager.GetBuffer<LocalNodeCache>(m_WasteArea, true).AsNativeArray().ToArray() : null;
            Require(oldCache == null || oldCache.Length == nodes.Length, "The native area node cache does not match its outline.");
            var owner = EntityManager.GetComponentData<Game.Objects.Transform>(m_Facility);
            if (baseline) m_LargerLotOldReach = nodes.Max(node => math.distance(node.m_Position.xz, owner.m_Position.xz));
            m_LargerLotNewReach = m_LargerLotOutline.Max(point => math.distance(point, owner.m_Position.xz));
            var replacement = new List<Node>();
            var cache = new List<LocalNodeCache>();
            int old = 0, added = 0, runs = 0;
            bool inAddition = false;
            foreach (var point in m_LargerLotOutline)
            {
                Require(math.all(math.isfinite(point)), "The enlargement contains an invalid terrain position.");
                if (old < nodes.Length && math.distance(point, nodes[old].m_Position.xz) < .03f)
                {
                    replacement.Add(nodes[old]);
                    if (oldCache != null) cache.Add(oldCache[old]);
                    old++;
                    inAddition = false;
                    continue;
                }
                Require(old >= 2, "The resize cannot alter the landfill's access anchor.");
                if (!inAddition) runs++;
                inAddition = true;
                added++;
                float3 position = AtPhysicalPoint(point);
                position.y = TerrainUtils.SampleHeight(ref terrain, position);
                replacement.Add(new Node(position, float.MinValue));
                if (oldCache != null)
                    cache.Add(new LocalNodeCache { m_Position = math.rotate(math.inverse(owner.m_Rotation), position - owner.m_Position), m_ParentMesh = -1 });
            }
            Require(perimeterQuad ? old >= 2 && added > 0 : old == nodes.Length && (baseline || added > 0 && runs == 1),
                perimeterQuad ? "The enlarged calibration quadrilateral must preserve the access endpoints." :
                    "The enlargement must preserve every original node and insert one continuous extension.");

            m_ShoulderDefinition = EntityManager.CreateEntity();
            EntityManager.AddComponentData(m_ShoulderDefinition, new CreationDefinition
            {
                m_Original = m_WasteArea,
                m_Owner = m_Facility,
                m_Prefab = EntityManager.GetComponentData<PrefabRef>(m_WasteArea).m_Prefab,
                m_Flags = CreationFlags.Relocate
            });
            var ring = EntityManager.AddBuffer<Node>(m_ShoulderDefinition);
            foreach (var point in replacement) ring.Add(point);
            if (oldCache != null)
            {
                var relocatedCache = EntityManager.AddBuffer<LocalNodeCache>(m_ShoulderDefinition);
                foreach (var point in cache) relocatedCache.Add(point);
            }
            EntityManager.AddComponent<Updated>(m_ShoulderDefinition);
            m_CheckFrame = UTime.frameCount + 12;
            m_Deadline = DateTime.UtcNow.AddSeconds(20);
            m_Step = Step.LargerLotPreview;
            Log($"LARGER_LOT_SUBMITTED candidate={m_LargerLotCandidate + 1} nodes={replacement.Count} oldAreaM2={m_LargerLotOldArea:F2} reachM={m_LargerLotNewReach:F2}");
        }

        private bool IsLargerCornerOutline(Entity area)
        {
            var nodes = EntityManager.GetBuffer<Node>(area, true);
            return nodes.Length == m_LargerLotOutline.Length &&
                Enumerable.Range(0, nodes.Length).All(i => math.distance(nodes[i].m_Position.xz, m_LargerLotOutline[i]) < .03f);
        }

        private void VerifyLargerCornerPreview()
        {
            Require(DateTime.UtcNow < m_Deadline && m_ShoulderTools.activeTool == m_ShoulderTool,
                "The native enlargement preview did not settle.");
            using var candidates = GetEntityQuery(ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Area>(),
                ComponentType.Exclude<Deleted>()).ToEntityArray(Allocator.Temp);
            foreach (var candidate in candidates)
            {
                var temp = EntityManager.GetComponentData<Temp>(candidate);
                if (temp.m_Original != m_WasteArea) continue;
                Require((temp.m_Flags & TempFlags.Modify) != 0 && IsLargerCornerOutline(candidate),
                    "Native resize preview differs from the screened enlargement.");
                var verdicts = ReadLargerLotVerdicts(candidate);
                string description = string.Join(";", verdicts.Select(issue => $"{issue.Type}@{issue.Position}"));
                if (m_LargerLotCandidate < 0)
                {
                    m_OriginalLotVerdicts = verdicts;
                    Log($"LARGER_LOT_ORIGINAL_LIMITS icons={description}");
                    ClearLargerLotPreview();
                    return;
                }
                bool nativePass = m_ShoulderTool.NativeAllowApply && !EntityManager.HasComponent<Error>(candidate);
                bool existingLimitsOnly = !nativePass && m_ShoulderTool.OriginalStillValid &&
                    OnlyKnownLotLimits(candidate, verdicts);
                if (EntityManager.HasComponent<Warning>(candidate) || EntityManager.HasComponent<Override>(candidate) ||
                    (!nativePass && !existingLimitsOnly))
                {
                    Log($"LARGER_LOT_REJECTED candidate={m_LargerLotCandidate + 1} canApply={m_ShoulderTool.NativeAllowApply} icons={description}");
                    ClearLargerLotPreview();
                    return;
                }
                if (existingLimitsOnly)
                    Log($"LARGER_LOT_EXISTING_LIMITS_ACCEPTED oldReachM={m_LargerLotOldReach:F2} newReachM={m_LargerLotNewReach:F2} icons={description}");
                m_ShoulderTool.Next = ApplyMode.Apply;
                m_CheckFrame = UTime.frameCount + 30;
                m_Deadline = DateTime.UtcNow.AddSeconds(20);
                m_Step = Step.LargerLotCommit;
                return;
            }
        }

        private List<(ErrorType Type, Entity Target, float2 Position)> ReadLargerLotVerdicts(Entity candidate)
        {
            var issues = new List<(ErrorType, Entity, float2)>();
            using var icons = GetEntityQuery(ComponentType.ReadOnly<Game.Notifications.Icon>(), ComponentType.ReadOnly<Owner>(),
                ComponentType.ReadOnly<PrefabRef>(), ComponentType.Exclude<Deleted>()).ToEntityArray(Allocator.Temp);
            foreach (var icon in icons)
            {
                if (EntityManager.GetComponentData<Owner>(icon).m_Owner != candidate) continue;
                var prefab = EntityManager.GetComponentData<PrefabRef>(icon).m_Prefab;
                if (!EntityManager.HasComponent<ToolErrorData>(prefab)) continue;
                var data = EntityManager.GetComponentData<Game.Notifications.Icon>(icon);
                Entity target = EntityManager.HasComponent<Target>(icon) ? EntityManager.GetComponentData<Target>(icon).m_Target : Entity.Null;
                issues.Add((EntityManager.GetComponentData<ToolErrorData>(prefab).m_Error, target, data.m_Location.xz));
            }
            return issues;
        }

        private bool OnlyKnownLotLimits(Entity candidate, List<(ErrorType Type, Entity Target, float2 Position)> verdicts)
        {
            using var errors = GetEntityQuery(ComponentType.ReadOnly<Error>(), ComponentType.ReadOnly<Temp>(),
                ComponentType.Exclude<Deleted>()).ToEntityArray(Allocator.Temp);
            if (errors.Length != 1 || errors[0] != candidate || verdicts.Count == 0 ||
                m_LargerLotNewReach > m_LargerLotOldReach + .03f) return false;
            var baseline = new List<(ErrorType Type, Entity Target, float2 Position)>(m_OriginalLotVerdicts);
            foreach (var issue in verdicts)
            {
                if (issue.Type != ErrorType.ExceedsCityLimits && issue.Type != ErrorType.LongDistance) return false;
                int match = baseline.FindIndex(prior => issue.Type == prior.Type && issue.Target == prior.Target &&
                    (issue.Type == ErrorType.LongDistance || math.distance(issue.Position, prior.Position) < .05f));
                if (match < 0) return false;
                baseline.RemoveAt(match);
            }
            return true;
        }

        private void ClearLargerLotPreview()
        {
            m_ShoulderTool.Next = ApplyMode.Clear;
            if (EntityManager.Exists(m_ShoulderDefinition) && !EntityManager.HasComponent<Deleted>(m_ShoulderDefinition))
                EntityManager.AddComponent<Deleted>(m_ShoulderDefinition);
            m_LargerLotCandidate++;
            if (m_LargerLotCandidate >= m_LargerLotCandidates.Length)
            {
                Finish("NO_NATIVE_LARGER_LOT");
                return;
            }
            m_CheckFrame = UTime.frameCount + 12;
            m_Deadline = DateTime.UtcNow.AddSeconds(20);
            m_Step = Step.LargerLotEmit;
        }

        private void VerifyLargerCornerCommit()
        {
            Require(DateTime.UtcNow < m_Deadline && EntityManager.Exists(m_WasteArea), "The native enlargement did not commit.");
            if (!IsLargerCornerOutline(m_WasteArea)) return;
            var geometry = EntityManager.GetComponentData<Geometry>(m_WasteArea);
            if (geometry.m_SurfaceArea <= m_LargerLotOldArea) return;
            Require(EntityManager.GetComponentData<Owner>(m_WasteArea).m_Owner == m_Facility &&
                !EntityManager.HasComponent<Temp>(m_WasteArea) && !EntityManager.HasComponent<Deleted>(m_WasteArea),
                "The enlarged lot changed native ownership.");
            var access = ReadTimedProtected().Where(row => row.StartsWith("Connection Lane|", StringComparison.Ordinal)).ToArray();
            var anchors = ReadLargerLotRoadAnchors(out bool fenced);
            bool sameOpening = fenced == m_LargerLotAccessFenced;
            bool sameRoadAnchors = anchors.Length == m_LargerLotAnchors.Length &&
                m_LargerLotAnchors.All(before => anchors.Any(after => math.distance(before, after) < .1f));
            File.WriteAllLines(Output("larger-lot-access-comparison.txt"),
                m_LargerLotAccess.Select(row => "before " + row).Concat(access.Select(row => "after " + row))
                    .Concat(m_LargerLotAnchors.Select(point => "before road anchor " + point))
                    .Concat(anchors.Select(point => "after road anchor " + point)));
            Require(sameOpening && sameRoadAnchors, "The resize affected the original access opening or road-side anchor.");
            Require(World.GetExistingSystemManaged<LandfillClosureSystem>().TryReadStorage(m_Facility, out _, out long capacity) &&
                capacity > m_LargerLotOldCapacity, "The native storage capacity did not increase.");
            if (EntityManager.Exists(m_ShoulderDefinition) && !EntityManager.HasComponent<Deleted>(m_ShoulderDefinition))
                EntityManager.AddComponent<Deleted>(m_ShoulderDefinition);
            m_ShoulderTools.activeTool = World.GetExistingSystemManaged<DefaultToolSystem>();
            m_LargerLotApplied = true;
            File.WriteAllText(Output("enlargement-candidate.txt"), (m_LargerLotCandidate + 1).ToString(CultureInfo.InvariantCulture));
            Log($"LARGER_LOT_COMMITTED candidate={m_LargerLotCandidate + 1} areaM2={geometry.m_SurfaceArea:F2} capacity={capacity} nodes={m_LargerLotOutline.Length} ownerExact=True openingExact=True roadAnchorsExact=True internalRouteExact={access.SequenceEqual(m_LargerLotAccess)}");
            SaveCopy(secondSiteSetup: true);
        }

        private float2[] ReadLargerLotRoadAnchors(out bool fenced)
        {
            var anchors = new List<float2>();
            fenced = false;
            foreach (var reference in EntityManager.GetBuffer<Game.Net.SubLane>(m_WasteArea, true))
            {
                Entity lane = reference.m_SubLane;
                if (TryPhysicalFence(lane, out var fence) && SameTimedEndpoints(fence.m_Bezier, m_LargerLotAccessStart, m_LargerLotAccessEnd))
                    fenced = true;
            }
            if (!EntityManager.HasBuffer<Game.Net.SubLane>(m_Facility)) return anchors.ToArray();
            // The lot's internal Connection Lanes are regenerated for its new shape.
            // Use the retained facility's road lanes for the external anchor check.
            foreach (var reference in EntityManager.GetBuffer<Game.Net.SubLane>(m_Facility, true))
            {
                Entity lane = reference.m_SubLane;
                if ((reference.m_PathMethods & Game.Pathfind.PathMethod.Road) == 0 || !EntityManager.Exists(lane) ||
                    EntityManager.HasComponent<Deleted>(lane) || !EntityManager.HasComponent<Game.Net.Curve>(lane)) continue;
                var path = EntityManager.GetComponentData<Game.Net.Curve>(lane).m_Bezier;
                float2 from = path.a.xz, to = path.d.xz;
                anchors.Add(math.dot(from - to, m_LargerLotAccessOutward) >= 0f ? from : to);
            }
            return anchors.ToArray();
        }
    }
}
#endif
