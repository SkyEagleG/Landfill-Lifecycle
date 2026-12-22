using System;
using System.Collections.Generic;
using System.Text;
using Unity.Entities;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    public partial class LandfillSurfacePrototype
    {
        // Read-only snapshot. No terrain jobs, route edits, quotes or persistent state.
        internal string ReadMeadowPreviewGeometry(Entity site, string key)
        {
            try
            {
                var ring = Ring(Source(site));
                var json = new StringBuilder();
                json.Append("[\"").Append(key).Append("\",[");
                for (int i = 0; i < ring.Count; ++i)
                {
                    var p = ring[i];
                    if (!math.all(math.isfinite(p))) return "";
                    if (i > 0) json.Append(',');
                    json.Append(FormattableString.Invariant($"[{p.x:R},{p.z:R}]"));
                }
                json.Append(']');
                var study = MeadowStudy(site, ring);
                if (study != null) json.Append(',').Append(study);
                return json.Append(']').ToString();
            }
            catch (InvalidOperationException) { return ""; }
        }

        private string MeadowStudy(Entity site, List<float3> ring)
        {
            var map = ReadParkHeightmap(site);
            if (map == null || map.Levels.Length > 100000) return null;
            var h = map.Header;
            var project = EM.GetComponentData<LandfillPreparationProject>(site);
            if (project.Area != h.Area || (project.Phase != PreparationPhase.Ready && project.Phase != PreparationPhase.Committed)
                || !ValidParkRange<LandfillParkPath>(site, h.Paths) || h.Paths.y > 32000
                || !math.all(math.isfinite(h.Scale)) || !math.all(h.Scale > 0) || !math.all(math.isfinite(h.Offset))) return null;
            var paths = EM.GetBuffer<LandfillParkPath>(site, true);
            var native = new List<float2>();
            var data = new StringBuilder(FormattableString.Invariant(
                $"[{h.Revision},[{h.Scale.x:R},{h.Scale.y:R},{h.Scale.z:R},{h.Offset.x:R},{h.Offset.z:R},{h.Offset.y:R}],["));
            for (int i = 0; i < h.Paths.y; ++i)
            {
                var v = paths[h.Paths.x + i];
                if (!math.all(math.isfinite(v.Point))) return null;
                if (v.Kind == 0) native.Add(v.Point);
                if (i > 0) data.Append(',');
                data.Append(FormattableString.Invariant($"[{v.Kind},{v.Piece},{v.Point.x:R},{v.Point.y:R}]"));
            }
            if (native.Count == ring.Count + 1 && math.all(native[0] == native[ring.Count])) native.RemoveAt(ring.Count);
            if (native.Count != ring.Count) return null;
            int start = native.FindIndex(p => math.distance(p, ring[0].xz) <= .05f);
            if (start < 0) return null;
            bool forward = true, reverse = true;
            for (int i = 0; i < ring.Count; ++i)
            {
                forward &= math.distance(native[(start + i) % ring.Count], ring[i].xz) <= .05f;
                reverse &= math.distance(native[(start + ring.Count - i) % ring.Count], ring[i].xz) <= .05f;
            }
            if (!forward && !reverse) return null;
            data.Append("],[");
            for (int i = 0; i < map.Levels.Length; ++i)
            {
                var v = map.Levels[i];
                if (v.Conversion < v.Cap) return null;
                if (i > 0) data.Append(',');
                data.Append('[').Append(v.Pixel.x).Append(',').Append(v.Pixel.y).Append(',')
                    .Append((int)v.Conversion).Append(',').Append(v.Block).Append(',')
                    .Append((int)v.Before).Append(',').Append((int)map.Grades[i].After).Append(',').Append((int)v.Cap).Append(']');
            }
            data.Append("],\"");
            if (ValidParkRange<LandfillParkChoice>(site,h.Plan) && h.Plan.y <= 65536)
            {
                var plan = EM.GetBuffer<LandfillParkChoice>(site,true);
                for (int i=0; i<h.Plan.y; ++i)
                {
                    char ch=(char)plan[h.Plan.x+i].Value;
                    if (ch=='|') break; // layout codes only, no duplicate mound geometry
                    if (ch==':' || ch==',' || ch=='-' || ch>='0' && ch<='9') data.Append(ch);
                }
            }
            return data.Append("\"]").ToString();
        }
    }
}
