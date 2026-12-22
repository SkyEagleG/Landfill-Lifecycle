using System;
using System.Collections.Generic;
using System.Text;
using Colossal.Serialization.Entities;
using Game.Simulation;
using Unity.Entities;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    public struct LandfillGradingProfile : IBufferElementData, ISerializable
    {
        internal int Edge;
        internal float Station;
        internal float3 Heights;

        public void Serialize<T>(T writer) where T : IWriter
        { writer.Write(Edge); writer.Write(Station); writer.Write(Heights); }

        public void Deserialize<T>(T reader) where T : IReader
        { reader.Read(out Edge); reader.Read(out Station); reader.Read(out Heights); }
    }

    public sealed partial class LandfillPreparationSystem
    {
        private Entity m_GradingProfileSite;
        private string m_GradingProfilePayload = "";

        private void SurveyGradingProfiles(Entity site, List<float3> ring)
        {
            if (m_GradingProfileSite == site) m_GradingProfileSite = Entity.Null;
            var profiles = EntityManager.HasBuffer<LandfillGradingProfile>(site)
                ? EntityManager.GetBuffer<LandfillGradingProfile>(site)
                : EntityManager.AddBuffer<LandfillGradingProfile>(site);
            profiles.Clear();
            foreach (var sample in CollectGradingProfiles(ring)) profiles.Add(sample);
        }

        private List<LandfillGradingProfile> CollectGradingProfiles(List<float3> ring, bool waitForPending = true)
        {
            var profiles = new List<LandfillGradingProfile>();
            var terrain = World.GetOrCreateSystemManaged<TerrainSystem>().GetHeightData(waitForPending);
            if (!terrain.isCreated) return profiles;
            float winding = 0f;
            for (int edge = 0; edge < ring.Count; edge++)
            {
                float2 a = ring[edge].xz, b = ring[(edge + 1) % ring.Count].xz;
                winding += a.x * b.y - b.x * a.y;
            }
            for (int edge = 0; edge < ring.Count; edge++)
            {
                float2 start = ring[edge].xz, delta = ring[(edge + 1) % ring.Count].xz - start;
                float length = math.length(delta);
                if (length < .1f) continue;
                float2 along = delta / length;
                float2 inward = new float2(-along.y, along.x) * math.sign(winding);
                int count = math.clamp((int)math.ceil(length / 24f), 1, 32);
                for (int i = 0; i < count; i++)
                {
                    float station = (i + .5f) * length / count;
                    float2 rim = start + along * station;
                    var heights = new float3(SampleGradeHeight(ref terrain, rim + 24f * inward),
                        SampleGradeHeight(ref terrain, rim), SampleGradeHeight(ref terrain, rim - 24f * inward));
                    if (math.all(math.isfinite(heights))) profiles.Add(new LandfillGradingProfile {
                        Edge = edge, Station = station, Heights = heights
                    });
                }
            }
            return profiles;
        }

        private static float SampleGradeHeight(ref TerrainHeightData terrain, float2 point) =>
            TerrainUtils.SampleHeight(ref terrain, new float3(point.x, 0, point.y));

        internal static float GradingSurveyRun(IEnumerable<LandfillGradingProfile> profiles)
        {
            float reach = MaxGradeRun;
            foreach (var profile in profiles)
            {
                float crest = profile.Heights.x;
                float rise = math.max(1f, crest - math.min(profile.Heights.y, profile.Heights.z));
                // Cover the shallowest offered slope plus a margin beyond its projected toe.
                reach = math.max(reach, math.ceil(10f * rise + 8f));
            }
            return reach;
        }

        internal static bool ReadInwardGradeRise(LandfillGradingProfile[] samples, int edge, float start, float end, out float rise)
        {
            rise = 0f;
            if (samples == null) return false;
            float nearest = float.PositiveInfinity, nearestRise = 0f;
            int count = 0;
            foreach (var sample in samples)
            {
                if (sample.Edge != edge) continue;
                float current = math.max(1f, sample.Heights.x - sample.Heights.z);
                float distance = math.abs(sample.Station - (start + end) * .5f);
                if (distance < nearest) { nearest = distance; nearestRise = current; }
                if (sample.Station < start || sample.Station > end) continue;
                rise += current;
                count++;
            }
            rise = count == 0 ? nearestRise : rise / count;
            return rise > 0f;
        }

        internal string ReadGradingProfiles(Entity site)
        {
            if (!EntityManager.HasBuffer<LandfillGradingProfile>(site)) return "";
            if (m_GradingProfileSite == site) return m_GradingProfilePayload;
            m_GradingProfilePayload = EncodeGradingProfiles(
                EntityManager.GetBuffer<LandfillGradingProfile>(site, true).AsNativeArray().ToArray());
            m_GradingProfileSite = site;
            return m_GradingProfilePayload;
        }

        private static string EncodeGradingProfiles(IEnumerable<LandfillGradingProfile> profiles)
        {
            var output = new StringBuilder("[");
            foreach (var sample in profiles)
            {
                if (output.Length > 1) output.Append(',');
                output.Append(FormattableString.Invariant(
                    $"[{sample.Edge},{sample.Station:F2},{sample.Heights.x:F2},{sample.Heights.y:F2},{sample.Heights.z:F2}]"));
            }
            return output.Append(']').ToString();
        }
    }
}
