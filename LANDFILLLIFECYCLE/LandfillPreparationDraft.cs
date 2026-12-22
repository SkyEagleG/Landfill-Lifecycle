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
    public struct LandfillGradingSubsection : IBufferElementData, ISerializable
    {
        internal const float CornerSetback = 7f;
        internal int Edge, Width, Range;
        internal FixedList128Bytes<int3> Mounds;

        public void Serialize<T>(T writer) where T : IWriter
        {
            writer.Write(Edge);
            writer.Write(Width);
            writer.Write(Range);
            writer.Write(Mounds.Length);
            foreach (var point in Mounds) writer.Write(point);
        }

        public void Deserialize<T>(T reader) where T : IReader
        {
            reader.Read(out Edge);
            reader.Read(out Width);
            reader.Read(out Range);
            reader.Read(out int count);
            Mounds.Clear();
            if (count < 1 || count > 5) throw new InvalidOperationException("Invalid subsection mound count.");
            for (int i = 0; i < count; i++)
            {
                reader.Read(out int3 point);
                Mounds.Add(point);
            }
        }
    }

    public struct LandfillGradingMound : IBufferElementData, ISerializable
    {
        internal int Edge;
        internal int3 Millimetres;
        internal float2 Center => (float2)Millimetres.xy / 1000f;
        internal float Radius => Millimetres.z / 1000f;

        public void Serialize<T>(T writer) where T : IWriter { writer.Write(Edge); writer.Write(Millimetres); }
        public void Deserialize<T>(T reader) where T : IReader { reader.Read(out Edge); reader.Read(out Millimetres); }
    }

    public struct LandfillRecommendedGradeStamp : IComponentData, ISerializable
    {
        internal uint2 Draft, Obstacles;
        internal int Confirmed;

        public void Serialize<T>(T writer) where T : IWriter
        {
            writer.Write(Draft.x);
            writer.Write(Draft.y);
            writer.Write(Obstacles.x);
            writer.Write(Obstacles.y);
            writer.Write(Confirmed);
        }

        public void Deserialize<T>(T reader) where T : IReader
        {
            reader.Read(out Draft.x);
            reader.Read(out Draft.y);
            reader.Read(out Obstacles.x);
            reader.Read(out Obstacles.y);
            reader.Read(out Confirmed);
        }
    }

    public struct LandfillPreparationDraft : IComponentData, ISerializable
    {
        internal uint Survey;
        internal FixedList4096Bytes<int> Choices;

        public void Serialize<T>(T writer) where T : IWriter
        {
            writer.Write(Survey);
            writer.Write(Choices.Length);
            foreach (int choice in Choices) writer.Write(choice);
        }

        public void Deserialize<T>(T reader) where T : IReader
        {
            reader.Read(out Survey);
            reader.Read(out int count);
            Choices.Clear();
            if (count < 0 || count > Choices.Capacity) throw new InvalidOperationException("Invalid grading draft length.");
            for (int index = 0; index < count; index++)
            {
                reader.Read(out int choice);
                Choices.Add(choice);
            }
        }
    }

    public sealed partial class LandfillPreparationSystem
    {
        private const int DraftSectionBase = 512;
        private const int DraftRatioBase = 11;
        private const int DraftWidthCount = 4;
        private const int PlateauLayout = 7;
        private const int WidePadLayout = 8;
        // 9-12 spread and 13-16 clustered, two through five mounds.
        private const int OblongPadLayout = 17;
        private const int UniformLayout = 18;
        private const int LastDestination = UniformLayout;
        internal static bool UsesUniform(int width) => width / DraftWidthCount / DraftRatioBase == UniformLayout;
        internal const string RatioDraftPreviewOnly =
            "This slope draft is saved. This physical preview supports only inward slopes with a fitted receiving layout.";

        internal static int DraftRatio(int width) => width / DraftWidthCount % DraftRatioBase;
        private static bool DraftUsesPlateau(int width) => width / DraftWidthCount / DraftRatioBase is PlateauLayout or WidePadLayout or OblongPadLayout;
        internal static int DraftMoundCount(int width)
        {
            int layout = width / DraftWidthCount / DraftRatioBase;
            if (layout == UniformLayout) return 0;
            if (layout >= 9 && layout <= 16) return 2 + (layout - 9) % 4;
            return layout >= 3 && layout <= 6 ? layout - 1 : layout > 0 ? 1 : 0;
        }

        internal static void ReadGradingEdgeRange(int packed, float length, out float start, out float end)
        {
            int section = packed / 6;
            float count = math.ceil(length / 8f);
            start = section == 0 ? 0f : length * (section % DraftSectionBase) / count;
            end = section == 0 ? length : length * (section / DraftSectionBase) / count;
        }
        private bool ReadDraftSurvey(Entity facility, out LandfillPreparationProject project, out uint signature, out int edgeCount)
        {
            signature = 0;
            edgeCount = 0;
            if (!TryRead(facility, out project) || !EntityManager.HasBuffer<LandfillPreparationOutline>(facility)) return false;
            var outline = EntityManager.GetBuffer<LandfillPreparationOutline>(facility, true);
            edgeCount = outline.Length;
            if (edgeCount < 3 || edgeCount > 256) return false;
            signature = math.hash(new uint4((uint)project.Capacity, (uint)(project.Capacity >> 32),
                math.hash(math.asuint(project.Interior)), math.hash(math.asuint(project.InnerRim))));
            foreach (var point in outline)
                signature = math.hash(new uint2(signature, math.hash(math.asuint(point.Position))));
            return true;
        }

        private static float2[] ReadGradingFootprint(DynamicBuffer<LandfillPreparationOutline> outline)
        {
            var footprint = new float2[outline.Length];
            for (int index = 0; index < footprint.Length; index++)
                footprint[index] = outline[index].Position.xz;
            return footprint;
        }

        internal string ReadGradingDraft(Entity facility)
        {
            if (!ReadDraftSurvey(facility, out _, out uint signature, out int count)) return "";
            var result = new StringBuilder(signature.ToString(CultureInfo.InvariantCulture)).Append(':');
            if (!EntityManager.HasComponent<LandfillPreparationDraft>(facility)) return result.ToString();
            var draft = EntityManager.GetComponentData<LandfillPreparationDraft>(facility);
            if (draft.Survey != signature || draft.Choices.Length != count * 3) return result.ToString();
            for (int index = 0; index < draft.Choices.Length; index++)
            {
                if (index > 0) result.Append(',');
                result.Append(draft.Choices[index].ToString(CultureInfo.InvariantCulture));
            }
            if (EntityManager.HasBuffer<LandfillGradingMound>(facility))
            {
                char separator = '|';
                foreach (var mound in EntityManager.GetBuffer<LandfillGradingMound>(facility, true))
                {
                    int3 position = mound.Millimetres;
                    result.Append(separator).Append(FormattableString.Invariant($"{mound.Edge},{position.x},{position.y},{position.z}"));
                    separator = ';';
                }
            }
            if (EntityManager.HasBuffer<LandfillGradingSubsection>(facility))
                foreach (var section in EntityManager.GetBuffer<LandfillGradingSubsection>(facility, true))
                {
                    result.Append(FormattableString.Invariant($"~{section.Edge},{section.Width},{section.Range}/"));
                    bool first = true;
                    foreach (var point in section.Mounds)
                    {
                        if (!first) result.Append(';');
                        result.Append(FormattableString.Invariant($"{point.x},{point.y},{point.z}"));
                        first = false;
                    }
                }
            return result.ToString();
        }

        internal bool TryPrepareGradingDraft(Entity facility, string request, out LandfillPreparationDraft draft, out string message)
            => TryPrepareGradingDraft(facility, request, out draft, out _, out message);

        internal bool TryPrepareGradingDraft(Entity facility, string request, out LandfillPreparationDraft draft,
            out FixedList4096Bytes<LandfillGradingMound> mounds, out string message)
            => TryPrepareGradingDraft(facility, request, out draft, out mounds, out _, out message);

        internal bool TryPrepareGradingDraft(Entity facility, string request, out LandfillPreparationDraft draft,
            out FixedList4096Bytes<LandfillGradingMound> mounds, out List<LandfillGradingSubsection> extra, out string message)
        {
            extra = null;
            string[] parts = request?.Split('~');
            if (!TryReadPrimaryDraft(facility, request?.Length <= 12000 ? parts[0] : null, out draft, out mounds, out message))
                return false;
            if (parts.Length == 1) return true;
            if (UsesExteriorSubsections(draft))
                return TryReadExtraSections(facility, parts, draft, out extra, out message, exterior: true);
#if LANDFILL_PREPARATION_TRIAL
            if (World.GetExistingSystemManaged<LandfillPreparationTrial>()?.UsesTimedButton(facility) == true)
                return TryReadExtraSections(facility, parts, draft, out extra, out message);
#endif
            message = "Subsection grading is available on the designated disposable preview landfill.";
            return false;
        }

        private bool TryReadExtraSections(Entity facility, string[] parts, LandfillPreparationDraft draft,
            out List<LandfillGradingSubsection> result, out string message, bool exterior = false)
        {
            result = new List<LandfillGradingSubsection>();
            message = "Subsection grading needs one edge with the same treatment across its subsections.";
            var footprint = ReadGradingFootprint(EntityManager.GetBuffer<LandfillPreparationOutline>(facility, true));
            var occupied = new Dictionary<int, List<float2>>();
            const string invalidRange = "Subsections overlap or leave no clear length next to the original corner.";
            message = invalidRange;
            for (int edge = 0; edge < footprint.Length; edge++)
            {
                int i = edge * 3;
                if (draft.Choices[i] == 0) continue;
                if (!exterior && (occupied.Count != 0 || draft.Choices[i] < 2 || DraftRatio(draft.Choices[i + 1]) < 2))
                    return false;
                occupied.Add(edge, new List<float2>());
                if (!AddRange(edge, draft.Choices[i + 2])) return false;
            }
            for (int index = 1; index < parts.Length; index++)
            {
                int split = parts[index].IndexOf('/');
                if (split < 0) return false;
                var fields = parts[index].Substring(0, split).Split(',');
                if (fields.Length != 3 ||
                    !int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out int edge) || !occupied.ContainsKey(edge) ||
                    !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out int width) ||
                    !int.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out int range) ||
                    !AddRange(edge, range)) return false;
                var choices = new int[draft.Choices.Length];
                choices[edge * 3] = draft.Choices[edge * 3];
                choices[edge * 3 + 1] = width;
                choices[edge * 3 + 2] = range;
                string rows = string.Join(";", Array.ConvertAll(parts[index].Substring(split + 1).Split(';'),
                    row => FormattableString.Invariant($"{edge},{row}")));
                string encoded = FormattableString.Invariant($"{draft.Survey}:{string.Join(",", choices)}");
                if (split < parts[index].Length - 1) encoded += "|" + rows;
                if (!TryReadPrimaryDraft(facility, encoded, out _, out var mounds, out message)) return false;
                var section = new LandfillGradingSubsection { Edge = edge, Width = width, Range = range };
                foreach (var mound in mounds) section.Mounds.Add(mound.Millimetres);
                result.Add(section);
                message = invalidRange;
            }
            message = "";
            return true;

            bool AddRange(int edge, int range)
            {
                float length = math.distance(footprint[edge], footprint[(edge + 1) % footprint.Length]);
                if (exterior) {
                    ReadGradingEdgeRange(range, length, out float start, out float end);
                    if ((start <= 0 && draft.Choices[((edge + footprint.Length - 1) % footprint.Length) * 3] == 3) ||
                        (end >= length && draft.Choices[((edge + 1) % footprint.Length) * 3] == 3)) return false;
                }
                return TryAddSubsectionRange(range, length, occupied[edge], exterior);
            }
        }

        private static bool TryAddSubsectionRange(int packed, float length, List<float2> occupied, bool exterior)
        {
            if (packed < 6 || packed >= 6 * DraftSectionBase * DraftSectionBase) return false;
            ReadGradingEdgeRange(packed, length, out float start, out float end);
            if (start < 0 || end > length + .001f) return false;
            if (!exterior)
            {
                start = math.max(start, LandfillGradingSubsection.CornerSetback);
                end = math.min(end, length - LandfillGradingSubsection.CornerSetback);
            }
            if (end <= start) return false;
            foreach (var span in occupied)
                if (span.x < end && start < span.y) return false;
            occupied.Add(new float2(start, end));
            return true;
        }

        private bool TryReadPrimaryDraft(Entity facility, string request, out LandfillPreparationDraft draft,
            out FixedList4096Bytes<LandfillGradingMound> mounds, out string message)
        {
            draft = default;
            mounds = default;
            message = "Select a landfill with a recorded outline to save a grading draft.";
            if (string.IsNullOrEmpty(request) || request.Length > 12000 ||
                !ReadDraftSurvey(facility, out _, out uint signature, out int count))
                return false;
            try
            {
                int separator = request.IndexOf(':');
                if (separator < 1 || !uint.TryParse(request.Substring(0, separator), NumberStyles.None,
                    CultureInfo.InvariantCulture, out uint supplied) || supplied != signature)
                {
                    message = "The surveyed landfill changed. Reopen or resurvey it before saving a draft.";
                    return false;
                }
                int geometry = request.IndexOf('|', separator + 1);
                string[] values = request.Substring(separator + 1, (geometry < 0 ? request.Length : geometry) - separator - 1).Split(',');
                message = "The draft does not match the surveyed edge count.";
                if (values.Length != count * 3) return false;
                draft.Survey = signature;
                message = "A grading draft choice is invalid.";
                var outline = EntityManager.GetBuffer<LandfillPreparationOutline>(facility, true);
                for (int i = 0; i < values.Length; i++)
                {
                    int field = i % 3;
                    if (!int.TryParse(values[i], NumberStyles.None, CultureInfo.InvariantCulture, out int value) ||
                        value > (field == 0 ? 4 : field == 1 ? DraftWidthCount * DraftRatioBase * (LastDestination + 1) - 1 :
                            6 * DraftSectionBase * DraftSectionBase - 1)) return false;
                    if (field == 1 && value >= DraftWidthCount)
                    {
                        int slope = value / DraftWidthCount;
                        int ratio = slope % DraftRatioBase;
                        int destination = slope / DraftRatioBase;
                        int treatment = draft.Choices[i - 1];
                        if (treatment < 2 || ratio < 2 || destination > 0 && treatment == 2 ||
                            !EntityManager.HasBuffer<LandfillGradingProfile>(facility)) return false;
                    }
                    if (field == 2 && value >= 6)
                    {
                        int edge = i / 3, from = value / 6 % DraftSectionBase, to = value / 6 / DraftSectionBase;
                        float length = math.distance(outline[edge].Position.xz, outline[(edge + 1) % count].Position.xz);
                        if (from >= to || to > math.ceil(length / 8f) || draft.Choices[i - 2] < 2) return false;
                    }
                    draft.Choices.Add(value);
                }
                var counts = new int[count];
                bool sharedPerimeterPad = false;
#if LANDFILL_PREPARATION_TRIAL
                sharedPerimeterPad = geometry < 0 &&
                    World.GetExistingSystemManaged<LandfillPreparationTrial>()?.UsesPerimeterPadTrial(facility) == true;
#endif
                if (geometry >= 0)
                {
                    message = "The draft contains an invalid mound footprint.";
                    var footprint = ReadGradingFootprint(outline);
                    foreach (string row in request.Substring(geometry + 1).Split(';'))
                    {
                        string[] fields = row.Split(',');
                        if (fields.Length != 4 || mounds.Length == mounds.Capacity ||
                            !int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out int edge) || edge >= count ||
                            !int.TryParse(fields[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int x) ||
                            !int.TryParse(fields[2], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int z) ||
                            !int.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out int radius) ||
                            Math.Abs((long)x) > 10000000 || Math.Abs((long)z) > 10000000 || radius <= 0 ||
                            DraftRatio(draft.Choices[edge * 3 + 1]) < 2 ||
                            ++counts[edge] > DraftMoundCount(draft.Choices[edge * 3 + 1])) return false;
                        var mound = new LandfillGradingMound { Edge = edge, Millimetres = new int3(x, z, radius) };
                        if (!LandfillGradingFootprints.MoundFits(footprint, mound.Center, mound.Radius))
                        {
                            message = $"A mound for Edge {edge + 1} does not fit inside the surveyed landfill with its 4 m setback.";
                            return false;
                        }
                        mounds.Add(mound);
                    }
                }
                for (int edge = 0; edge < count; edge++)
                {
                    int slope = draft.Choices[edge * 3 + 1];
                    bool inwardRatio = draft.Choices[edge * 3] == 3 && DraftRatio(slope) >= 2;
                    if (inwardRatio && !UsesUniform(slope) && !sharedPerimeterPad && (counts[edge] == 0 || counts[edge] != DraftMoundCount(slope)))
                    {
                        message = $"Choose a fitted mound layout for Edge {edge + 1} before approving.";
                        return false;
                    }
                    if (counts[edge] != 0 && counts[edge] != DraftMoundCount(slope)) return false;
                }
                message = "";
                return true;
            }
            catch (InvalidOperationException error) { message = error.Message; return false; }
        }

        internal bool HasGradingDraft(Entity facility) => EntityManager.Exists(facility) &&
            EntityManager.HasComponent<LandfillPreparationDraft>(facility);

        internal static bool IsApprovedGradingDraft(string draft) =>
            draft.Length != 0 && draft[draft.Length - 1] != ':';

        internal bool CanApproveExistingGrade(Entity facility)
        {
            if (!TryRead(facility, out var project) || project.Phase != PreparationPhase.Surveyed ||
                project.CoverQueued || !HasGradingDraft(facility)) return false;
            return IsUnchangedGradeDraft(facility);
        }

        private bool IsUnchangedGradeDraft(Entity facility)
        {
            if (!HasGradingDraft(facility)) return false;
            var draft = EntityManager.GetComponentData<LandfillPreparationDraft>(facility);
            if (draft.Choices.Length == 0 || draft.Choices.Length % 3 != 0) return false;
            for (int index = 0; index < draft.Choices.Length; index += 3)
                if (draft.Choices[index] != 0) return false;
            return true;
        }

        internal bool ApproveExistingGradeForCover(Entity facility)
        {
            if (!CanApproveExistingGrade(facility)) return false;
            var project = EntityManager.GetComponentData<LandfillPreparationProject>(facility);
            project.Design = PreparationDesign.KeepGrade;
            project.QuotedRevision = 0;
            project.Phase = PreparationPhase.Ready;
            EntityManager.SetComponentData(facility, project);
            return true;
        }

        internal string ValidateGradingSurveyForCover(Entity facility, bool physicalRatioPreview = false)
        {
            if (!ReadDraftSurvey(facility, out var project, out uint signature, out int count) || !HasGradingDraft(facility))
                return "Survey the landfill and approve a grading plan before starting Pre-capping.";
            if (!SurveyOutlineMatches(facility, project.Area))
                return "The landfill outline no longer matches the approved plan.";
            if (!m_Closure.TryReadStorage(facility, out long waste, out long capacity))
                return "The landfill’s live storage is unavailable.";
            if (capacity != project.Capacity)
                return $"Landfill capacity changed from {project.Capacity:N0} to {capacity:N0} since the grading survey.";
            bool partialPerimeterTest = false;
#if LANDFILL_PREPARATION_TRIAL
            partialPerimeterTest = physicalRatioPreview &&
                World.GetExistingSystemManaged<LandfillPreparationTrial>()?.AllowsPartialPerimeterTrial(facility) == true;
#endif
            if (waste < capacity && !partialPerimeterTest)
                return $"The landfill is {capacity - waste:N0} units short of full capacity.";
            var draft = EntityManager.GetComponentData<LandfillPreparationDraft>(facility);
            if (draft.Survey != signature || draft.Choices.Length != count * 3)
                return "The saved grading draft uses a different survey. Reopen the grading draft and save it against the current outline.";
            if (EntityManager.HasBuffer<LandfillOutwardGradeCell>(facility))
            {
                if (UsesInteriorGrade(draft) && !EntityManager.HasBuffer<LandfillGradingSubsection>(facility))
                    return PlayerOutwardCellCount(facility) > 0 && EntityManager.HasBuffer<LandfillGradingMound>(facility)
                        ? "" : "Recalculate the inward plan and its waste destinations against the current survey.";
                bool hasSubsections = EntityManager.HasBuffer<LandfillGradingSubsection>(facility);
                if (hasSubsections && UsesExteriorSubsections(draft)) return ValidateExteriorSubsections(facility, draft);
                int independent = hasSubsections ? 0 : IndependentShoulderCount(draft);
                if (independent > 0)
                {
                    if (!EntityManager.HasBuffer<LandfillCornerFinish>(facility) || PlayerOutwardCellCount(facility) == 0)
                        return "Recalculate the shoulder plan against the current survey.";
                    var exterior = EntityManager.GetBuffer<LandfillCornerFinish>(facility, true);
                    if (exterior.Length != independent) return "The saved plan is missing a shoulder surface.";
                    var seen = new HashSet<int>();
                    var dirtEdges = new HashSet<int>();
                    // Hybrid smoothing can need imported fill even on a waste surface.
                    var hybridEdges = new HashSet<int>();
                    foreach (var piece in exterior)
                    {
                        if (piece.Node < 0 || piece.Node >= count || !seen.Add(piece.Node) ||
                            draft.Choices[piece.Node * 3] != (piece.Dirt ? 2 : 4) ||
                            piece.Surface.Length < 3 || piece.Fence.Length < 2)
                            return "The saved plan is missing a matching shoulder surface or fence.";
                        if (piece.Dirt) dirtEdges.Add(piece.Node + 1);
                        else hybridEdges.Add(piece.Node + 1);
                    }
                    // Only a continuous, shared fence endpoint is a constructed join.
                    var joinedCorners = new HashSet<int>();
                    foreach (var before in exterior)
                    foreach (var after in exterior)
                        if ((before.Node + 1) % count == after.Node &&
                            math.distancesq(before.Fence[before.Fence.Length-1], after.Fence[0]) < .000001f)
                            joinedCorners.Add(-(after.Node + 1));
                    if (EntityManager.HasBuffer<LandfillGradingTopsoil>(facility))
                        foreach (var soil in EntityManager.GetBuffer<LandfillGradingTopsoil>(facility, true))
                            if (!(dirtEdges.Remove(soil.Location) || hybridEdges.Remove(soil.Location) || joinedCorners.Remove(soil.Location)) || !math.isfinite(soil.Volume) || soil.Volume <= 0 || soil.Volume > 1e9)
                                return "The imported soil does not match the outward shoulders.";
                    return dirtEdges.Count == 0 ? "" : "The saved plan is missing an outward shoulder soil quote.";
                }
                int shoulder = RecordedShoulderEdge(draft, hasSubsections);
                if (shoulder >= 0)
                {
                    bool dirt = draft.Choices[shoulder * 3] == 2;
                    if (!EntityManager.HasBuffer<LandfillCornerFinish>(facility) || PlayerOutwardCellCount(facility) == 0)
                        return "Recalculate the shoulder plan against the current survey.";
                    var exterior = EntityManager.GetBuffer<LandfillCornerFinish>(facility, true);
                    int expected = hasSubsections ? 1 + EntityManager.GetBuffer<LandfillGradingSubsection>(facility, true).Length : 1;
                    if (exterior.Length != expected) return "The saved grade is missing a shoulder surface.";
                    foreach (var piece in exterior)
                        if (piece.Node != shoulder || piece.Dirt != dirt || piece.Surface.Length < 3 || piece.Fence.Length < 2)
                            return "The saved grade is missing a matching shoulder surface or fence.";
                    if (!dirt)
                        return EntityManager.HasBuffer<LandfillGradingTopsoil>(facility)
                            ? "The hybrid shoulder should use relocated waste." : "";
                    if (EntityManager.HasBuffer<LandfillGradingTopsoil>(facility))
                    {
                        var soil = EntityManager.GetBuffer<LandfillGradingTopsoil>(facility, true);
                        if (soil.Length == 1 && soil[0].Location == shoulder + 1 && math.isfinite(soil[0].Volume) &&
                            soil[0].Volume > 0 && soil[0].Volume <= 1e9) return "";
                    }
                    return "The mixed grade is missing the outward shoulder soil quote.";
                }
                return PlayerOutwardCellCount(facility) > 0 && UsesPlayerOutwardFit(facility, draft, out _) &&
                    EntityManager.HasBuffer<LandfillCornerFinish>(facility) &&
                    EntityManager.GetBuffer<LandfillCornerFinish>(facility, true).Length == 1
                    ? "" : "Recalculate the connected outward plan against the current survey.";
            }
            if (EntityManager.HasBuffer<LandfillGradingMound>(facility))
            {
                var footprint = ReadGradingFootprint(EntityManager.GetBuffer<LandfillPreparationOutline>(facility, true));
                foreach (var mound in EntityManager.GetBuffer<LandfillGradingMound>(facility, true))
                    if (!LandfillGradingFootprints.MoundFits(footprint, mound.Center, mound.Radius))
                        return $"A saved mound for Edge {mound.Edge + 1} no longer fits the landfill. Review the receiving layout.";
            }
            for (int index = 0; index < draft.Choices.Length; index += 3)
            {
                if (draft.Choices[index] == 1)
                    return "Retaining walls are planned for a later version. Choose an Early Access treatment for this edge.";
                int treatment = draft.Choices[index];
                int destination = draft.Choices[index + 2] % 6;
                if (DraftRatio(draft.Choices[index + 1]) == 0 && (treatment == 3 || (treatment == 4 && destination != 3)))
                {
                    bool rim = destination == 1 || destination == 5;
                    if ((rim ? project.RimUnits : project.InteriorUnits) == 0)
                        return $"Edge {index / 3 + 1} needs a clear {(rim ? "inner-rim" : "interior")} receiving spot. Choose another grading plan.";
                }
                if (draft.Choices[index + 1] >= DraftWidthCount)
                {
#if LANDFILL_PREPARATION_TRIAL
                    if (physicalRatioPreview &&
                        World.GetExistingSystemManaged<LandfillPreparationTrial>()?.UsesMixedCornerTrial(facility, draft.Choices[index]) == true)
                        continue;
#endif
                    if (!physicalRatioPreview)
                        return "This slope draft is saved as a preview. This build can grade a connected pair of outward edges.";
                    if (draft.Choices[index] != 3) return RatioDraftPreviewOnly;
#if LANDFILL_PREPARATION_TRIAL
                    if (partialPerimeterTest &&
                        World.GetExistingSystemManaged<LandfillPreparationTrial>()?.UsesPerimeterPadTrial(facility) == true)
                        continue;
#endif
                    if (UsesUniform(draft.Choices[index + 1]) && PlayerOutwardCellCount(facility) > 0) continue;
                    if (!EntityManager.HasBuffer<LandfillGradingMound>(facility) || DraftMoundCount(draft.Choices[index + 1]) == 0)
                        return $"Choose and save a fitted mound layout for Edge {index / 3 + 1} before starting Pre-capping.";
                    int found = 0;
                    foreach (var mound in EntityManager.GetBuffer<LandfillGradingMound>(facility, true))
                        if (mound.Edge == index / 3) found++;
                    if (found != DraftMoundCount(draft.Choices[index + 1]))
                        return $"Reopen and save the mound footprints for Edge {index / 3 + 1}.";
                }
            }
            return "";
        }
    }
}
