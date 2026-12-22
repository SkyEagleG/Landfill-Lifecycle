#if LANDFILL_PREPARATION_TRIAL
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Colossal.Mathematics;
using Game.Areas;
using Game.Common;
using Game.Net;
using Game.Pathfind;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using SecondaryLane = Game.Net.SecondaryLane;
using SubLane = Game.Net.SubLane;

namespace LANDFILLLIFECYCLE
{
    public sealed partial class LandfillPreparationTrial
    {
        private const int UnchangedFenceSection = -1;

        private void ReplaceUntouchedTimedStock()
        {
            var stock = new List<(Entity Entity, Bezier4x3 Curve)>();
            var occupied = new HashSet<int>();
            foreach (var reference in EntityManager.GetBuffer<SubLane>(m_WasteArea, true))
            {
                Entity entity = reference.m_SubLane;
                if (EntityManager.HasComponent<Lane>(entity))
                {
                    var lane = EntityManager.GetComponentData<Lane>(entity);
                    occupied.Add(lane.m_StartNode.GetLaneIndex());
                    occupied.Add(lane.m_MiddleNode.GetLaneIndex());
                    occupied.Add(lane.m_EndNode.GetLaneIndex());
                }
                if (TryPhysicalFence(entity, out var curve) && TimedStockSection(curve) < 0 &&
                    !EntityManager.HasComponent<Overridden>(entity) &&
                    (!EntityManager.HasBuffer<CutRange>(entity) || EntityManager.GetBuffer<CutRange>(entity, true).Length == 0))
                    stock.Add((entity, curve.m_Bezier));
            }
            if (stock.Count == 0) return;

            // Reserve distinct path nodes before changing the perimeter. Timed shoulder and corner spans
            // allocate their own ranges above these nodes.
            var pathNodes = new List<int>(stock.Count);
            for (int node = LandfillOutwardFenceRoute.FirstReplacementNode - 3; node > 0 && pathNodes.Count < stock.Count; node -= 3)
                if (!occupied.Contains(node) && !occupied.Contains(node + 1) && !occupied.Contains(node + 2))
                    pathNodes.Add(node);
            Require(pathNodes.Count == stock.Count, "The remaining landfill fence needs more free path nodes.");
            var holds = new List<LandfillCornerFenceHold>(stock.Count);
            try
            {
                for (int i = 0; i < stock.Count; i++)
                {
                    var source = stock[i];
                    var hold = new LandfillCornerFenceHold { Incoming = source.Curve, Outgoing = source.Curve };
                    hold.Replacements.Add(CloneTimedFence(source.Entity, m_WasteArea, UnchangedFenceSection, i,
                        source.Curve, firstPathNode: pathNodes[i]));
                    holds.Add(hold);
                }
            }
            catch
            {
                foreach (var hold in holds) EntityManager.AddComponent<Deleted>(hold.Replacements[0]);
                throw;
            }
            if (!EntityManager.HasBuffer<LandfillCornerFenceHold>(m_WasteArea))
                EntityManager.AddBuffer<LandfillCornerFenceHold>(m_WasteArea);
            var buffer = EntityManager.GetBuffer<LandfillCornerFenceHold>(m_WasteArea);
            foreach (var hold in holds) buffer.Add(hold);
            foreach (var source in stock) EntityManager.AddComponent<Deleted>(source.Entity);
            Log($"TIMED_STOCK_REPLACED spans={stock.Count} unchangedGeometry=True");
        }

        private bool IsUnchangedTimedFence(Entity entity) =>
            EntityManager.HasComponent<LandfillTimedFencePiece>(entity) &&
            EntityManager.GetComponentData<LandfillTimedFencePiece>(entity).Section == UnchangedFenceSection;

        private bool TryPlanTimedFence(ref LandfillTimedSection section)
        {
            int matches = 0;
            foreach (var reference in EntityManager.GetBuffer<SubLane>(m_WasteArea, true))
            {
                Entity lane = reference.m_SubLane;
                if (!TryPhysicalFence(lane, out var curve) || EntityManager.HasComponent<Overridden>(lane) ||
                    EntityManager.HasBuffer<CutRange>(lane) && EntityManager.GetBuffer<CutRange>(lane, true).Length > 0) continue;
                if (MathUtils.Distance(curve.m_Bezier.xz, section.Rim, out _) > .2f) continue;
                float2 direction = math.normalize(curve.m_Bezier.d.xz - curve.m_Bezier.a.xz);
                MathUtils.Distance(curve.m_Bezier.xz, section.Rim - TimedHalfSpan * direction, out float start);
                MathUtils.Distance(curve.m_Bezier.xz, section.Rim + TimedHalfSpan * direction, out float end);
                if (start <= 0f || end >= 1f || end <= start) continue;
                section.Stock = curve.m_Bezier;
                section.Start = start;
                section.End = end;
                matches++;
            }
            return matches == 1;
        }

        private static bool SameTimedEndpoints(Bezier4x3 curve, float2 a, float2 b)
        {
            const float tolerance = .15f;
            float2 start = curve.a.xz, end = curve.d.xz;
            return math.distance(start, a) < tolerance && math.distance(end, b) < tolerance ||
                math.distance(start, b) < tolerance && math.distance(end, a) < tolerance;
        }

        private int TimedStockSection(Curve curve) => m_TimedSections == null ? -1 : Array.FindIndex(m_TimedSections,
            section => SameTimedEndpoints(curve.m_Bezier, section.Stock.a.xz, section.Stock.d.xz));

        private void OpenTimedFences()
        {
            var matches = new Entity[m_TimedSections.Length];
            foreach (var reference in EntityManager.GetBuffer<SubLane>(m_WasteArea, true))
            {
                Entity lane = reference.m_SubLane;
                if (!TryPhysicalFence(lane, out var curve)) continue;
                int section = TimedStockSection(curve);
                if (section < 0) continue;
                Require(matches[section] == Entity.Null, "A stock fence match is ambiguous.");
                matches[section] = lane;
            }
            Require(matches.All(entity => entity != Entity.Null), "A selected stock fence changed before opening.");
            for (int i = 0; i < matches.Length; i++)
            {
                var section = m_TimedSections[i];
                CloneTimedFence(matches[i], m_WasteArea, i, 0, MathUtils.Cut(section.Stock, new Bounds1(0f, section.Start)));
                CloneTimedFence(matches[i], m_WasteArea, i, 2, MathUtils.Cut(section.Stock, new Bounds1(section.End, 1f)));
                EntityManager.AddComponent<Deleted>(matches[i]);
            }
        }

        private Entity CloneTimedFence(Entity source, Entity owner, int section, int span, Bezier4x3 curve,
            Entity original = default, int firstPathNode = -1)
        {
            Entity copy = EntityManager.Instantiate(source);
            if (EntityManager.HasComponent<Disabled>(copy)) EntityManager.RemoveComponent<Disabled>(copy);
            int node = firstPathNode >= 0 ? firstPathNode : ushort.MaxValue - 64 + section * 8 + span * 2;
            EntityManager.SetComponentData(copy, new Lane {
                m_StartNode = new PathNode(owner, (ushort)node),
                m_MiddleNode = new PathNode(owner, (ushort)(node + 1)),
                m_EndNode = new PathNode(owner, (ushort)(node + 2))
            });
            EntityManager.SetComponentData(copy, new Curve { m_Bezier = curve, m_Length = MathUtils.Length(curve) });
            if (original == Entity.Null)
            {
                if (EntityManager.HasComponent<SecondaryLane>(copy)) EntityManager.RemoveComponent<SecondaryLane>(copy);
                var piece = new LandfillTimedFencePiece { Section = section, Span = span };
                if (EntityManager.HasComponent<LandfillTimedFencePiece>(copy)) EntityManager.SetComponentData(copy, piece);
                else EntityManager.AddComponentData(copy, piece);
            }
            else EntityManager.SetComponentData(copy, new Temp(original, TempFlags.Select));
            if (!EntityManager.HasComponent<Created>(copy)) EntityManager.AddComponent<Created>(copy);
            if (!EntityManager.HasComponent<Updated>(copy)) EntityManager.AddComponent<Updated>(copy);
            return copy;
        }

        private void CloseTimedFences()
        {
            var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
            for (int i = 0; i < m_TimedSections.Length; i++)
            {
                var section = m_TimedSections[i];
                var curve = MathUtils.Cut(section.Stock, new Bounds1(section.Start, section.End));
                curve.b.xz += 14f * section.Outward;
                curve.c.xz += 14f * section.Outward;
                curve.b.y = TerrainUtils.SampleHeight(ref terrain, curve.b);
                curve.c.y = TerrainUtils.SampleHeight(ref terrain, curve.c);
                var pieces = ReadTimedFencePieces(i);
                CloneTimedFence(pieces[0], m_WasteArea, i, 1, curve);
                Log($"TIMED_OUTER_FENCE section={i + 1} lengthM={MathUtils.Length(curve):F2}");
            }
        }

        private Entity[] ReadTimedFencePieces(int section)
        {
            var result = new Entity[3];
            foreach (var reference in EntityManager.GetBuffer<SubLane>(m_WasteArea, true))
            {
                Entity lane = reference.m_SubLane;
                if (!EntityManager.HasComponent<LandfillTimedFencePiece>(lane) || EntityManager.HasComponent<Deleted>(lane)) continue;
                var piece = EntityManager.GetComponentData<LandfillTimedFencePiece>(lane);
                if (piece.Section != section) continue;
                Require((uint)piece.Span < result.Length && result[piece.Span] == Entity.Null &&
                    EntityManager.GetComponentData<Owner>(lane).m_Owner == m_WasteArea, "A timed fence segment has invalid ownership or is duplicated.");
                result[piece.Span] = lane;
            }
            return result;
        }

        internal void GuardTimedFences(EntityQuery live, EntityQuery temporary)
        {
            if (m_TestRegularFenceHold || !m_TimedTrial || m_TimedSections == null || m_Step == Step.Setup || m_Step == Step.Off ||
                !EntityManager.HasComponent<LandfillTimedPreparation>(m_Facility) ||
                EntityManager.GetComponentData<LandfillTimedPreparation>(m_Facility).Stage < TimedPreparationStage.Open) return;
            if (!live.IsEmptyIgnoreFilter)
            {
                using var lanes = live.ToEntityArray(Allocator.Temp);
                foreach (Entity lane in lanes)
                {
                    if (!TryPhysicalFence(lane, out var curve) || TimedStockSection(curve) < 0) continue;
                    EntityManager.DestroyEntity(lane);
                    m_TimedBlocked++;
                }
            }
            if (m_ApprovedCornerFinish || temporary.IsEmptyIgnoreFilter) return;
            using var previews = temporary.ToEntityArray(Allocator.Temp);
            foreach (Entity lane in previews)
            {
                var owner = EntityManager.GetComponentData<Owner>(lane).m_Owner;
                if (!EntityManager.HasComponent<Temp>(owner) || EntityManager.HasComponent<Deleted>(owner)) continue;
                var temp = EntityManager.GetComponentData<Temp>(owner);
                if (temp.m_Original != m_WasteArea || temp.m_Flags != TempFlags.Select ||
                    EntityManager.GetComponentData<Temp>(lane).m_Flags != TempFlags.Select ||
                    !TryPhysicalFence(lane, owner, out var curve)) continue;
                int index = TimedStockSection(curve);
                if (index < 0) continue;
                var pieces = ReadTimedFencePieces(index);
                if (pieces[0] == Entity.Null || pieces[2] == Entity.Null) continue;
                for (int span = 0; span < pieces.Length; span++)
                {
                    Entity piece = pieces[span];
                    if (piece != Entity.Null)
                        CloneTimedFence(lane, owner, index, span, EntityManager.GetComponentData<Curve>(piece).m_Bezier, piece);
                }
                EntityManager.DestroyEntity(lane);
            }
        }

        private void VerifyTimedFences(bool outward)
        {
            Require(ReadTimedProtected().SequenceEqual(File.ReadAllLines(Output("protected-timed.txt"))),
                "The original area, capacity, an access lane, or an unselected fence changed.");
            RecordTimedGaps(EntityManager.GetBuffer<Game.Areas.Node>(m_WasteArea, true)
                .AsNativeArray().ToArray().Select(node => node.m_Position.xz).ToArray(), verify: true);
            foreach (var lane in EntityManager.GetBuffer<SubLane>(m_WasteArea, true))
                Require(!TryPhysicalFence(lane.m_SubLane, out var curve) || TimedStockSection(curve) < 0,
                    "A stock lane has returned through one of the selected sections.");
            for (int i = 0; i < m_TimedSections.Length; i++)
            {
                var s = m_TimedSections[i];
                var pieces = ReadTimedFencePieces(i);
                Require(pieces[0] != Entity.Null && pieces[2] != Entity.Null && (pieces[1] != Entity.Null) == outward,
                    "The section fence does not match the current stage.");
                var first = EntityManager.GetComponentData<Curve>(pieces[0]).m_Bezier;
                var last = EntityManager.GetComponentData<Curve>(pieces[2]).m_Bezier;
                Require(first.Equals(MathUtils.Cut(s.Stock, new Bounds1(0f, s.Start))) &&
                    last.Equals(MathUtils.Cut(s.Stock, new Bounds1(s.End, 1f))), "A surviving stock-aligned fence span moved.");
                if (!outward) continue;
                var middle = EntityManager.GetComponentData<Curve>(pieces[1]).m_Bezier;
                Require(math.distance(first.d, middle.a) < .002f && math.distance(middle.d, last.a) < .002f &&
                    math.dot(MathUtils.Position(middle, .5f).xz - s.Rim, s.Outward) > 9f,
                    "The outward fence does not connect to the preserved spans.");
            }
        }

        private string[] ReadTimedProtected()
        {
            var result = new List<string>();
            var prefabs = World.GetExistingSystemManaged<PrefabSystem>();
            var geometry = EntityManager.GetComponentData<Geometry>(m_WasteArea);
            Entity prefab = EntityManager.GetComponentData<PrefabRef>(m_WasteArea).m_Prefab;
            int capacity = AreaUtils.CalculateStorageCapacity(geometry, EntityManager.GetComponentData<StorageAreaData>(prefab));
            result.Add(FormattableString.Invariant($"capacity={capacity} area={geometry.m_SurfaceArea:R}"));
            foreach (var node in EntityManager.GetBuffer<Game.Areas.Node>(m_WasteArea, true))
                result.Add(FormattableString.Invariant($"node={node.m_Position.x:R},{node.m_Position.z:R}"));
            foreach (var item in EntityManager.GetBuffer<SubLane>(m_WasteArea, true))
            {
                Entity lane = item.m_SubLane;
                if (!EntityManager.Exists(lane) || EntityManager.HasComponent<Deleted>(lane) ||
                    (EntityManager.HasComponent<LandfillTimedFencePiece>(lane) && !IsUnchangedTimedFence(lane)) ||
                    !EntityManager.HasComponent<Curve>(lane)) continue;
                if (TryPhysicalFence(lane, out var stock) && TimedStockSection(stock) >= 0) continue;
                var curve = EntityManager.GetComponentData<Curve>(lane).m_Bezier;
                string name = prefabs.GetPrefab<PrefabBase>(EntityManager.GetComponentData<PrefabRef>(lane)).name;
                string line = $"{name}|{item.m_PathMethods}|{DescribeFenceCurve(curve)}";
                result.Add(line);
                if (EntityManager.HasBuffer<CutRange>(lane))
                    foreach (var cut in EntityManager.GetBuffer<CutRange>(lane, true))
                        result.Add(FormattableString.Invariant($"cut={line}|{cut.m_CurveDelta.min:R}|{cut.m_CurveDelta.max:R}"));
            }
            return result.OrderBy(line => line, StringComparer.Ordinal).ToArray();
        }

        private void RecordTimedGaps(float2[] outline, bool verify)
        {
            var gaps = new List<string>();
            for (int i = 0; i < outline.Length; i++)
            {
                if (m_TimedSections.Any(section => section.Edge == i)) continue;
                float2 a = outline[i], b = outline[(i + 1) % outline.Length];
                bool fenced = false;
                foreach (var item in EntityManager.GetBuffer<SubLane>(m_WasteArea, true))
                {
                    Entity lane = item.m_SubLane;
                    if (TryPhysicalFence(lane, out var curve) && SameTimedEndpoints(curve.m_Bezier, a, b) ||
                        EntityManager.Exists(lane) && !EntityManager.HasComponent<Deleted>(lane) && IsUnchangedTimedFence(lane) &&
                        SameTimedEndpoints(EntityManager.GetComponentData<Curve>(lane).m_Bezier, a, b))
                        fenced = true;
                }
                if (!fenced) gaps.Add(FormattableString.Invariant($"edge={i + 1} {a}->{b}"));
            }
            if (verify) Require(gaps.SequenceEqual(File.ReadAllLines(Output("access-gaps.txt"))), "The original unfenced stretches changed.");
            else
            {
                Require(gaps.Count > 0, "The source checkpoint had no existing perimeter gaps.");
                File.WriteAllLines(Output("access-gaps.txt"), gaps);
                Log($"TIMED_ACCESS_BASELINE openEdges={gaps.Count}");
            }
        }
    }
}
#endif
