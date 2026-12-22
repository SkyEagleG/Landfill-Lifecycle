using System;
using System.Collections.Generic;
using System.Globalization;
using Colossal.Serialization.Entities;
using Unity.Entities;

namespace LANDFILLLIFECYCLE
{
    public struct LandfillGradingTopsoil : IBufferElementData, ISerializable
    {
        // Positive identifiers are one-based edges. Negative identifiers are one-based corners.
        internal int Location;
        internal double Volume;

        public void Serialize<T>(T writer) where T : IWriter
        {
            writer.Write(Location);
            writer.Write(Volume);
        }

        public void Deserialize<T>(T reader) where T : IReader
        {
            reader.Read(out Location);
            reader.Read(out Volume);
        }

        internal static bool TryRead(string payload, LandfillPreparationDraft draft, out List<LandfillGradingTopsoil> lines)
        {
            lines = null;
            if (payload == null) return true;
            int count = draft.Choices.Length / 3;
            if (payload.Length == 0 || payload.Length > count * 64) return false;
            lines = new List<LandfillGradingTopsoil>();
            var used = new HashSet<int>();
            foreach (string row in payload.Split(';'))
            {
                string[] fields = row.Split(',');
                if (fields.Length != 2 ||
                    !int.TryParse(fields[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int location) ||
                    location < -count || location > count || location == 0 || !used.Add(location) ||
                    !double.TryParse(fields[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double volume) ||
                    !(volume > 0 && volume <= 1e9)) return false;
                int index = Math.Abs(location) - 1;
                if (draft.Choices[index * 3] != 2 &&
                    (location > 0 || draft.Choices[((index + count - 1) % count) * 3] != 2)) return false;
                lines.Add(new LandfillGradingTopsoil { Location = location, Volume = volume });
            }
            return true;
        }

        internal static bool MatchesExteriorCorners(List<LandfillGradingTopsoil> lines, List<LandfillCornerFinish> corners)
        {
            if (lines == null) return true;
            var dirtNodes = new HashSet<int>();
            if (corners != null)
                foreach (var corner in corners)
                    if (corner.Dirt && corner.Surface.Length > 0) dirtNodes.Add(corner.Node);
            foreach (var line in lines)
                if (line.Location < 0 && !dirtNodes.Contains(-line.Location - 1)) return false;
            return true;
        }
    }

    public sealed partial class LandfillPreparationSystem
    {
        internal string ReadGradingTopsoil(Entity facility, bool log = false)
        {
            if (!EntityManager.HasBuffer<LandfillGradingTopsoil>(facility) ||
                !IsApprovedGradingDraft(ReadGradingDraft(facility))) return "";
            var lines = new List<string>();
            double total = 0;
            foreach (var line in EntityManager.GetBuffer<LandfillGradingTopsoil>(facility, true))
            {
                total += line.Volume;
                lines.Add(FormattableString.Invariant($"[{line.Location},{line.Volume:R}]"));
            }
            if (lines.Count == 0) return "";
            string quote = FormattableString.Invariant($"{{\"total\":{total:R},\"locations\":[{string.Join(",", lines)}]}}");
            if (log) Mod.log.Info($"GRADING_IMPORTED_TOPSOIL facility={facility} quoteM3={quote}");
            return quote;
        }
    }
}
