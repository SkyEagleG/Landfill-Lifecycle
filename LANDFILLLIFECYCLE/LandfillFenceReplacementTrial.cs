#if LANDFILL_PREPARATION_TRIAL
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using Colossal.Mathematics;
using Colossal.Serialization.Entities;
using Game.Common;
using Game.Net;
using Game.Pathfind;
using Game.Simulation;
using Unity.Entities;
using Unity.Mathematics;
using UTime = UnityEngine.Time;

namespace LANDFILLLIFECYCLE
{
    public struct LandfillFenceTrialPiece : IComponentData, ISerializable
    {
        internal int Index;
        public void Serialize<T>(T writer) where T : IWriter => writer.Write(Index);
        public void Deserialize<T>(T reader) where T : IReader => reader.Read(out Index);
    }

    public sealed partial class LandfillPreparationTrial
    {
        private const string FenceSaveName = "South MountainT - Edge 9 Fence Replacement Trial";
        private bool m_FenceReplacement, m_FenceReload, m_FenceRefreshed;

        private void StartFenceReplacement()
        {
            VerifyFenceTerrain();
            FocusWasteRibbon(AtPhysicalPoint(m_PhysicalRecord.Rim));
            VerifyPhysicalFenceAbsent();
            if (m_FenceReload)
            {
                m_Step = Step.FenceVerification;
            }
            else
            {
                if (!EntityManager.HasComponent<Updated>(m_WasteArea)) EntityManager.AddComponent<Updated>(m_WasteArea);
                m_Step = Step.FenceReplacement;
            }
            m_CheckFrame = UTime.frameCount + 90;
        }

        private void PlaceFenceReplacement()
        {
            VerifyFenceTerrain();
            Require(ReadPhysicalProtected().SequenceEqual(File.ReadAllLines(Output("protected-before.txt"))),
                "The stock refresh changed an unrelated lane or landfill value.");
            var stock = Entity.Null;
            Curve original = default;
            foreach (var lane in EntityManager.GetBuffer<SubLane>(m_WasteArea, true))
            {
                if (!TryPhysicalFence(lane.m_SubLane, out var curve) || !IsPhysicalTarget(curve)) continue;
                Require(stock == Entity.Null, "The regenerated stock lane is ambiguous.");
                stock = lane.m_SubLane;
                original = curve;
            }
            Require(stock != Entity.Null && !EntityManager.HasComponent<Overridden>(stock) &&
                (!EntityManager.HasBuffer<CutRange>(stock) || EntityManager.GetBuffer<CutRange>(stock, true).Length == 0),
                "The stock lane did not regenerate as a single uncut fence.");
            File.WriteAllLines(Output("fence-protected.txt"), ReadPhysicalProtected(includeCuts: true));

            var bezier = original.m_Bezier;
            float2 along = math.normalize(bezier.d.xz - bezier.a.xz);
            float2 outward = m_PhysicalRecord.Outward;
            float2 rim = m_PhysicalRecord.Rim;
            MathUtils.Distance(bezier.xz, rim - 4.75f * along, out float start);
            MathUtils.Distance(bezier.xz, rim + 4.75f * along, out float end);
            var middle = MathUtils.Cut(bezier, new Bounds1(start, end));
            Require(start > 0f && end < 1f && end > start && math.distance(middle.a.xz, middle.d.xz) is > 9f and < 10f,
                "The replacement span could not be matched to the measured shoulder.");
            var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
            middle.b.xz += 4f * outward;
            middle.c.xz += 4f * outward;
            middle.b.y = TerrainUtils.SampleHeight(ref terrain, middle.b);
            middle.c.y = TerrainUtils.SampleHeight(ref terrain, middle.c);
            var pieces = new[] { MathUtils.Cut(bezier, new Bounds1(0f, start)), middle,
                MathUtils.Cut(bezier, new Bounds1(end, 1f)) };
            Require(pieces[0].a.Equals(bezier.a) && pieces[2].d.Equals(bezier.d) &&
                math.distance(pieces[0].d, pieces[1].a) < .001f && math.distance(pieces[1].d, pieces[2].a) < .001f,
                "The fence pieces do not join at the preserved stock endpoints.");
            File.WriteAllLines(Output("fence-curves.txt"), pieces.Select(DescribeFenceCurve));
            for (int index = 0; index < pieces.Length; index++)
            {
                Entity piece = EntityManager.Instantiate(stock);
                EntityManager.RemoveComponent<SecondaryLane>(piece);
                EntityManager.AddComponentData(piece, new LandfillFenceTrialPiece { Index = index });
                EntityManager.SetComponentData(piece, new Curve { m_Bezier = pieces[index], m_Length = MathUtils.Length(pieces[index]) });
                int node = ushort.MaxValue - 32 + index * 2;
                EntityManager.SetComponentData(piece, new Lane {
                    m_StartNode = new PathNode(m_WasteArea, (ushort)node),
                    m_MiddleNode = new PathNode(m_WasteArea, (ushort)(node + 1)),
                    m_EndNode = new PathNode(m_WasteArea, (ushort)(node + 2))
                });
                if (!EntityManager.HasComponent<Created>(piece)) EntityManager.AddComponent<Created>(piece);
                if (!EntityManager.HasComponent<Updated>(piece)) EntityManager.AddComponent<Updated>(piece);
            }
            Require(ClearPhysicalFence() == 1, "The regenerated stock lane could not be removed.");
            Log($"FENCE_PLACED stockM={original.m_Length:F2} replacedM={math.distance(middle.a.xz, middle.d.xz):F2} replacementM={MathUtils.Length(middle):F2}");
            m_Step = Step.FenceVerification;
            m_CheckFrame = UTime.frameCount + 90;
        }

        private void VerifyFenceReplacement()
        {
            VerifyFenceTerrain();
            if (!m_FenceReload && m_FenceRefreshed && ClearPhysicalFence() != 0)
            {
                Require(m_PhysicalFenceMarks <= 2, "The stock fence kept regenerating.");
                m_CheckFrame = UTime.frameCount + 90;
                return;
            }
            CheckSavedFence();
            if (!m_FenceReload && !m_FenceRefreshed)
            {
                m_FenceRefreshed = true;
                if (!EntityManager.HasComponent<Updated>(m_WasteArea)) EntityManager.AddComponent<Updated>(m_WasteArea);
                m_CheckFrame = UTime.frameCount + 90;
                return;
            }
            Log($"FENCE_VERIFIED reload={m_FenceReload} pieces=3 preservedCurves=2 accessAndCutsExact=True terrainExact=True stockClears={m_PhysicalFenceMarks}");
            if (m_FenceReload) Finish("FENCE_RELOAD_COMPLETE");
            else SaveCopy();
        }

        private void CheckSavedFence(bool allowWasteChange = false, bool observeStockRegeneration = false)
        {
            if (!observeStockRegeneration) VerifyPhysicalFenceAbsent();
            var protectedNow = ReadPhysicalProtected(includeCuts: true);
            var protectedBefore = File.ReadAllLines(Output("fence-protected.txt"));
            if (allowWasteChange)
            {
                protectedNow[0] = protectedNow[0].Substring(protectedNow[0].IndexOf(" capacity=", StringComparison.Ordinal));
                protectedBefore[0] = protectedBefore[0].Substring(protectedBefore[0].IndexOf(" capacity=", StringComparison.Ordinal));
            }
            Require(protectedNow.SequenceEqual(protectedBefore),
                "An unrelated fence, access gap, or landfill value changed.");
            var expected = File.ReadAllLines(Output("fence-curves.txt"));
            var observed = new string[3];
            foreach (var lane in EntityManager.GetBuffer<SubLane>(m_WasteArea, true))
            {
                Entity entity = lane.m_SubLane;
                if (!EntityManager.Exists(entity) || !EntityManager.HasComponent<LandfillFenceTrialPiece>(entity) ||
                    EntityManager.HasComponent<Deleted>(entity)) continue;
                int index = EntityManager.GetComponentData<LandfillFenceTrialPiece>(entity).Index;
                Require(index >= 0 && index < observed.Length && observed[index] == null &&
                    EntityManager.GetComponentData<Owner>(entity).m_Owner == m_WasteArea &&
                    EntityManager.HasComponent<UtilityLane>(entity) &&
                    !EntityManager.HasComponent<Overridden>(entity) &&
                    (!EntityManager.HasBuffer<CutRange>(entity) || EntityManager.GetBuffer<CutRange>(entity, true).Length == 0),
                    "The replacement fence has invalid ownership, duplicates, or an unexpected gap.");
                observed[index] = DescribeFenceCurve(EntityManager.GetComponentData<Curve>(entity).m_Bezier);
            }
            Require(expected.SequenceEqual(observed), "The two preserved fence curves or the new span are missing or changed.");
        }

        private void VerifyFenceTerrain()
        {
            Require(m_Simulation.selectedSpeed == 0f, "The fence test requires a paused city.");
            var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
            var expected = File.ReadAllLines(Output("physical-composed-after.txt"))
                .Select(value => float.Parse(value, CultureInfo.InvariantCulture)).ToArray();
            float[] actual = ReadPhysicalHeights(ref terrain);
            Require(PhysicalBytes(ReadPhysicalRaw()).SequenceEqual(File.ReadAllBytes(Output("physical-base-after.bin"))) &&
                actual.Length == expected.Length && actual.Zip(expected, (a, b) => math.abs(a - b)).Max() < .001f,
                "The accepted terrain differs from the previously verified grade.");
        }

        private static string DescribeFenceCurve(Bezier4x3 curve) =>
            string.Join("|", PhysicalVector(curve.a), PhysicalVector(curve.b), PhysicalVector(curve.c), PhysicalVector(curve.d));
    }
}
#endif
