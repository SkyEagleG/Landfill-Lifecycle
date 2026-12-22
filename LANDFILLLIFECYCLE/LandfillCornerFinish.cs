using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Colossal.Serialization.Entities;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    [InternalBufferCapacity(0)]
    public struct LandfillCornerFinish : IBufferElementData, ISerializable
    {
        internal int Node;
        internal bool Dirt, Shortened;
        internal FixedList512Bytes<float2> Surface, Fence;

        public void Serialize<T>(T writer) where T : IWriter
        {
            writer.Write(Node);
            writer.Write(Dirt);
            writer.Write(Shortened);
            WritePath(writer, Surface);
            WritePath(writer, Fence);
        }

        public void Deserialize<T>(T reader) where T : IReader
        {
            reader.Read(out Node);
            reader.Read(out Dirt);
            reader.Read(out Shortened);
            Surface = ReadPath(reader, allowEmpty: true, minimum: 3);
            Fence = ReadPath(reader, allowEmpty: false, minimum: 2);
        }

        private static void WritePath<T>(T writer, FixedList512Bytes<float2> path) where T : IWriter
        {
            writer.Write(path.Length);
            foreach (float2 point in path) writer.Write(point);
        }

        private static FixedList512Bytes<float2> ReadPath<T>(T reader, bool allowEmpty, int minimum) where T : IReader
        {
            reader.Read(out int count);
            var path = new FixedList512Bytes<float2>();
            if ((count < minimum && !(allowEmpty && count == 0)) || count > path.Capacity)
                throw new InvalidOperationException("Invalid grading corner path length.");
            for (int i = 0; i < count; i++)
            {
                reader.Read(out float2 point);
                path.Add(point);
            }
            return path;
        }

        internal static bool TryRead(string payload, LandfillPreparationDraft draft, float2[] outline, float surveyRun,
            out List<LandfillCornerFinish> result)
        {
            result = null;
            if (payload == null) return true;
            if (payload.Length == 0 || outline.Length * 3 != draft.Choices.Length || payload.Length > outline.Length * 1200)
                return false;
            result = new List<LandfillCornerFinish>();
            var nodes = new HashSet<int>();
            foreach (string row in payload.Split(';'))
            {
                string[] fields = row.Split('/');
                if (fields.Length != 4 || !int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out int node) ||
                    node >= outline.Length || !nodes.Add(node) || (fields[1] != "1" && fields[1] != "2" && fields[1] != "3"))
                    return false;
                if (!TryExteriorMaterial(draft, outline, node, out bool dirt)) return false;

                float2 origin = outline[node];
                int before = (node + outline.Length - 1) % outline.Length;
                int after = (node + 1) % outline.Length;
                float cornerRun = surveyRun + .1f;
                float reach = cornerRun + math.max(math.distance(outline[before], origin), math.distance(outline[after], origin));
                if (!TryPath(fields[3], origin, reach, 2, 19, out var fence)) return false;
                if (fields[1] == "3")
                {
                    if (fields[2].Length != 0 || fence.Length != 3 || math.distance(fence[1], origin) > .02f) return false;
                    result.Add(new LandfillCornerFinish { Node = node, Dirt = dirt, Fence = fence });
                    continue;
                }
                if (!TryPath(fields[2], origin, cornerRun, 3, 18, out var surface) || math.distance(surface[0], origin) > .02f) return false;
                // The fence can extend into the shoulder tie-ins, but must pass all surface toe points in order.
                int next = 1;
                foreach (float2 point in fence)
                    if (next < surface.Length && math.distance(point, surface[next]) < .02f) next++;
                if (next != surface.Length) return false;
                result.Add(new LandfillCornerFinish { Node = node, Dirt = dirt, Shortened = fields[1] == "2",
                    Surface = surface, Fence = fence });
            }
            return true;
        }

        internal static bool TryExteriorMaterial(LandfillPreparationDraft draft, float2[] outline, int node, out bool dirt)
        {
            dirt = false;
            if (node < 0 || node >= outline.Length || outline.Length * 3 != draft.Choices.Length) return false;
            int before = (node + outline.Length - 1) % outline.Length;
            int after = (node + 1) % outline.Length;
            int first = draft.Choices[before * 3], second = draft.Choices[node * 3];
            if ((first != 2 && first != 4) || (second != 2 && second != 4)) return false;
            float incomingLength = math.distance(outline[before], outline[node]);
            LandfillPreparationSystem.ReadGradingEdgeRange(draft.Choices[before * 3 + 2], incomingLength, out _, out float firstEnd);
            LandfillPreparationSystem.ReadGradingEdgeRange(draft.Choices[node * 3 + 2],
                math.distance(outline[node], outline[after]), out float secondStart, out _);
            if (firstEnd < incomingLength - .01f || secondStart > .01f) return false;
            dirt = first == 2 || second == 2;
            return true;
        }

        private static bool TryPath(string raw, float2 origin, float radius, int minimum, int maximum,
            out FixedList512Bytes<float2> path)
        {
            path = default;
            string[] coordinates = raw.Split(',');
            if (coordinates.Length % 2 != 0 || coordinates.Length < 2 * minimum || coordinates.Length > 2 * maximum)
                return false;
            for (int i = 0; i < coordinates.Length; i += 2)
            {
                if (!float.TryParse(coordinates[i], NumberStyles.Float, CultureInfo.InvariantCulture, out float x) ||
                    !float.TryParse(coordinates[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out float z))
                    return false;
                var point = new float2(x, z);
                if (!math.all(math.isfinite(point)) || math.distance(origin, point) > radius ||
                    (path.Length > 0 && math.distance(point, path[path.Length - 1]) < .001f))
                    return false;
                path.Add(point);
            }
            return true;
        }
    }

    public sealed partial class LandfillPreparationSystem
    {
        internal bool TryPrepareCornerFinish(Entity facility, LandfillPreparationDraft draft, string payload,
            out List<LandfillCornerFinish> result) =>
            LandfillCornerFinish.TryRead(payload, draft, payload == null ? Array.Empty<float2>() :
                ReadGradingFootprint(EntityManager.GetBuffer<LandfillPreparationOutline>(facility, true)),
                payload == null ? MaxGradeRun : GradingSurveyRun(ReadSurveyGradeProfiles(facility)), out result);

        internal string ReadCornerFinish(Entity facility, string approved)
        {
            if (!IsApprovedGradingDraft(approved) || !EntityManager.HasBuffer<LandfillCornerFinish>(facility) ||
                !EntityManager.HasBuffer<LandfillPreparationOutline>(facility) || !EntityManager.HasComponent<LandfillPreparationDraft>(facility))
                return "";
            var outline = ReadGradingFootprint(EntityManager.GetBuffer<LandfillPreparationOutline>(facility, true));
            var draft = EntityManager.GetComponentData<LandfillPreparationDraft>(facility);
            int shoulder = RecordedShoulderEdge(draft, EntityManager.HasBuffer<LandfillGradingSubsection>(facility));
            bool independent = IndependentShoulderCount(draft) > 0 && PlayerOutwardCellCount(facility) > 0;
            var result = new StringBuilder("[");
            foreach (var corner in EntityManager.GetBuffer<LandfillCornerFinish>(facility, true))
            {
                bool shoulderRecord = corner.Node >= 0 && corner.Node < outline.Length &&
                    (corner.Node == shoulder || independent) && draft.Choices[corner.Node * 3] == (corner.Dirt ? 2 : 4);
                if (!shoulderRecord &&
                    (!LandfillCornerFinish.TryExteriorMaterial(draft, outline, corner.Node, out bool dirt) || dirt != corner.Dirt)) continue;
                if (result.Length > 1) result.Append(',');
                result.Append(FormattableString.Invariant(
                    $"{{\"node\":{corner.Node},\"material\":\"{(corner.Dirt ? "dirt" : "waste")}\",\"status\":\"{(corner.Surface.Length == 0 ? "as-is" : corner.Shortened ? "shortened" : "full")}\",\"surface\":"));
                AppendPath(corner.Surface);
                if (shoulderRecord) result.Append(",\"edgeShoulder\":true");
                result.Append(",\"fence\":");
                AppendPath(corner.Fence);
                result.Append('}');
            }
            return result.Append(']').ToString();

            void AppendPath(FixedList512Bytes<float2> path)
            {
                result.Append('[');
                for (int i = 0; i < path.Length; i++)
                {
                    if (i > 0) result.Append(',');
                    result.Append(FormattableString.Invariant($"[{path[i].x:R},{path[i].y:R}]"));
                }
                result.Append(']');
            }
        }
    }
}
