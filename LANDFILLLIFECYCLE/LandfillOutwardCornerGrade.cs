using System;
using System.Collections.Generic;
using System.Linq;
using Game.Simulation;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    internal static class LandfillOutwardCornerGrade
    {
        internal const float DirtLap=.25f;
        private const double OutwardCutTolerance = .125;
        private const double ProfileSpacing = 4;
        private static readonly int[] OutwardTransitions = { 4, 6, 8, 10, 12, 16, 20 };
        private static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }

        private static float3 Position(float2 point) => new float3(point.x, 0f, point.y);

        internal static bool TrySelectJoin(LandfillPreparationDraft draft, float2[] outline, out int join)
        {
            join = -1;
            if (outline.Length < 3 || draft.Choices.Length != outline.Length * 3) return false;
            int outwardEdges = 0;
            for (int edge = 0; edge < outline.Length; edge++)
            {
                int treatment = draft.Choices[edge * 3];
                if (treatment == 0) continue;
                if (treatment != 2 || LandfillPreparationSystem.DraftRatio(draft.Choices[edge * 3 + 1]) < 2)
                    return false;
                outwardEdges++;
            }
            if (outwardEdges != 2) return false;
            for (int node = 0; node < outline.Length; node++)
                if (LandfillCornerFinish.TryExteriorMaterial(draft, outline, node, out bool dirt) && dirt)
                {
                    join = node;
                    return true;
                }
            return false;
        }

        private static float Cross(float2 first, float2 last) => first.x * last.y - first.y * last.x;

        internal static LandfillCornerFinish BuildCorner(int node, float2 origin, float2[] normals, float2 runs)
        {
            var finish = new LandfillCornerFinish { Node = node, Dirt = true };
            finish.Surface.Add(origin);
            float sweep = math.atan2(Cross(normals[0], normals[1]), math.dot(normals[0], normals[1]));
            for (int sample = 0; sample <= 16; sample++)
            {
                float fraction = sample / 16f;
                math.sincos(sweep * fraction, out float sin, out float cos);
                float2 direction = normals[0] * cos + new float2(-normals[0].y, normals[0].x) * sin;
                float2 point = origin + direction * math.lerp(runs.x, runs.y, fraction);
                finish.Surface.Add(point);
                finish.Fence.Add(point);
            }
            return finish;
        }

        internal static LandfillCornerFinish ConnectExterior(LandfillCornerFinish corner, float2[] outline,
            IReadOnlyList<float2> exterior, out int covered, IReadOnlyList<int> exteriorEdges = null)
        {
            int incoming = (corner.Node + outline.Length - 1) % outline.Length;
            int outgoing = (corner.Node + 1) % outline.Length;
            float2 origin = outline[corner.Node];
            float winding = 0;
            for (int i = 0; i < outline.Length; i++)
            {
                float2 a = outline[i] - origin, b = outline[(i + 1) % outline.Length] - origin;
                winding += a.x * b.y - a.y * b.x;
            }
            Require(exterior.Count > 0 && math.abs(winding) > .1f, "The approved outward plan needs a measured exterior footprint.");
            bool preserveCorner = corner.Surface.Length == 0;
            var entering = preserveCorner
                ? ReadShoulderEnvelope(origin, outline[incoming], -math.sign(winding), incoming, exterior, exteriorEdges)
                : ReadToe(outline[incoming], -math.sign(winding));
            var leaving = preserveCorner
                ? ReadShoulderEnvelope(origin, outline[outgoing], math.sign(winding), corner.Node, exterior, exteriorEdges)
                : ReadToe(outline[outgoing], math.sign(winding));
            Require(entering.Count >= 3 && leaving.Count >= 3,
                "Both outward shoulders need a measured exterior toe before placement.");
            entering.Reverse();
            var route = new List<float2>(entering);
            if (preserveCorner)
            {
                // The envelope ends on the stock edge. Follow that edge through the corner.
                route.Add(origin);
            }
            else
            {
                for (int point = 1; point < corner.Surface.Length; point += 2) route.Add(corner.Surface[point]);
                if (math.distancesq(route[route.Count - 1], corner.Surface[corner.Surface.Length - 1]) > .001f)
                    route.Add(corner.Surface[corner.Surface.Length - 1]);
            }
            route.AddRange(leaving);
            Require(route.Count < corner.Fence.Capacity && route.Count + 1 < corner.Surface.Capacity,
                "The connected outward perimeter exceeds its safe point budget.");
            // Put the closing boundary just inside the stock area so adjacent surface
            // triangles overlap along both shoulders. Keep the fence on the measured toe.
            float2 firstEdge = math.normalize(outline[incoming] - origin);
            float2 secondEdge = math.normalize(outline[outgoing] - origin);
            float2 insideIncoming = route[0] + new float2(firstEdge.y, -firstEdge.x) * (math.sign(winding) * 2f);
            float2 insideOutgoing = route[route.Count - 1] - new float2(secondEdge.y, -secondEdge.x) * (math.sign(winding) * 2f);
            float2 insideCorner = origin + math.normalizesafe(firstEdge + secondEdge) * 3f;
            var ring = new List<float2>();
            if (route.Count + 3 <= corner.Surface.Capacity && InsideRing(outline, insideIncoming) &&
                InsideRing(outline, insideOutgoing) && InsideRing(outline, insideCorner))
            {
                ring.Add(insideIncoming);
                ring.AddRange(route);
                ring.Add(insideOutgoing);
                ring.Add(insideCorner);
            }
            else if (!preserveCorner)
            {
                ring.Add(origin);
                ring.AddRange(route);
            }
            else throw new InvalidOperationException("The exterior shoulders could not overlap the stock surface.");
            if (!preserveCorner)
            {
                // Blend the toe and arc by distance, not vertex count. The arc
                // has many more points per metre than the surveyed banks.
                int firstArc = entering.Count, lastArc = route.Count - leaving.Count - 1;
                const int ringStart = 1;
                var station = new float[route.Count];
                for (int i = 1; i < route.Count; i++)
                    station[i] = station[i-1] + math.distance(route[i-1], route[i]);
                var protectedSamples = exterior.Where(p => InsideRing(ring, p)).ToArray();
                var original = route.ToArray();
                // At near-straight turns a radial arc can become a step. Spread
                // the reach difference along the banks, expanding the shallow
                // side first so the outline never cuts off measured fill.
                var axis = math.normalizesafe(secondEdge-firstEdge);
                var normal = new float2(axis.y,-axis.x)*math.sign(winding);
                float Across(float2 p) => math.dot(p-origin,axis);
                float Depth(float2 p) => math.dot(p-origin,normal);
                if (math.dot(firstEdge,secondEdge)<-.75f)
                {
                    int l=firstArc-1,r=lastArc+1;
                    while (l>1 && Across(original[l]) > -40f) l--;
                    while (r<original.Length-2 && Across(original[r]) < 40f) r++;
                    float span=Across(original[r])-Across(original[l]);
                    if (span>12f)
                    {
                        var trial=new List<float2>(ring);
                        var depths=new float[r-l+1];
                        float dx=span/(r-l);
                        for(int k=0;k<depths.Length;k++)
                        {
                            float at=Across(original[l])+dx*k;
                            float depth=0;
                            for(int j=l;j<=r;j++)
                                depth=math.max(depth,Depth(original[j])-.55f*math.abs(at-Across(original[j])));
                            foreach(var p in protectedSamples)
                                depth=math.max(depth,Depth(p)+.6f-.55f*math.abs(at-Across(p)));
                            depths[k]=depth;
                        }
                        for(int k=1;k<depths.Length-1;k++)
                        {
                            float d=math.max(depths[k],(depths[k-1]+depths[k+1])*.5f)+.56f*dx;
                            trial[ringStart+l+k]=origin+axis*(Across(original[l])+dx*k)+normal*d;
                        }
                        if (protectedSamples.All(p=>InsideRing(trial,p)))
                        {
                            ring=trial;
                            for(int k=l;k<=r;k++) original[k]=route[k]=ring[ringStart+k];
                            for(int k=1;k<route.Count;k++) station[k]=station[k-1]+math.distance(route[k-1],route[k]);
                        }
                    }
                }
                float radius = math.clamp(station[lastArc] - station[firstArc], 12f, 28f);
                for (float strength = 1f; strength >= .0625f; strength *= .5f)
                {
                    var trial = new List<float2>(ring);
                    for (int i = 2; i < route.Count - 2; i++)
                    {
                        float distance = math.max(0f, math.max(station[firstArc]-station[i], station[i]-station[lastArc]));
                        if (distance >= radius) continue;
                        float2 sum = default;
                        float total = 0;
                        for (int j = 1; j < original.Length - 1; j++)
                        {
                            float w = math.max(0f, 1f - math.abs(station[i]-station[j])/radius) *
                                (station[j+1]-station[j-1]);
                            sum += original[j]*w;
                            total += w;
                        }
                        if (total > 0)
                            trial[ringStart+i] = math.lerp(original[i], sum/total,
                                strength * (1f-math.smoothstep(0f,radius,distance)));
                    }
                    if (protectedSamples.Any(p => !InsideRing(trial,p))) continue;
                    ring = trial;
                    for (int i = 0; i < route.Count; i++) route[i] = ring[ringStart+i];
                    break;
                }
            }
            covered = exterior.Count(point => InsideRing(ring, point));
            Require(covered * 100 >= exterior.Count * 95,
                $"The connected footprint covers only {covered} of {exterior.Count} graded exterior samples.");
            corner.Surface.Clear();
            corner.Fence.Clear();
            foreach (var point in ring) corner.Surface.Add(point);
            foreach (var point in route) corner.Fence.Add(point);
            return corner;

            List<float2> ReadToe(float2 neighbor, float sign)
            {
                float2 segment = neighbor - origin;
                float length = math.length(segment);
                float2 along = segment / length, outward = new float2(along.y, -along.x) * sign;
                // Project onto this edge's exterior strip. The adjacent strip is
                // behind station zero at a convex turn. A 45 degree cutoff here
                // drops the deepest fill next to shallow turns.
                var strip = new List<float2>();
                float last = 0;
                foreach (float2 point in exterior)
                {
                    float2 offset = point - origin;
                    float station = math.dot(offset, along), depth = math.dot(offset, outward);
                    if (station <= 0f || station >= length || depth <= 0f) continue;
                    last = math.max(last, station);
                    strip.Add(new float2(station, depth));
                }
                if (last < 4f) return new List<float2>();
                float end = math.min(length - .5f, last + 1.5f);
                int count = math.clamp((int)math.ceil(end / 8f), 2, 20);
                float step = end / count;
                var depths = new float[count + 1];
                foreach (var sample in strip)
                {
                    int band = math.min(count - 1, (int)(sample.x / step));
                    depths[band] = math.max(depths[band], sample.y + 1.5f);
                    depths[band + 1] = math.max(depths[band + 1], sample.y + 1.5f);
                }
                var toe = new List<float2>();
                for (int i = 1; i <= count; i++)
                    if (depths[i] > 0) toe.Add(origin + along * (i * step) + outward * depths[i]);
                toe.Add(origin + along * end);
                return toe;
            }
        }

        internal static LandfillCornerFinish BuildSingleShoulder(float2[] outline, int edge, float winding,
            IReadOnlyList<float2> exterior, bool dirt)
        {
            float2 origin = outline[edge], neighbor = outline[(edge + 1) % outline.Length];
            var route = ReadShoulderEnvelope(origin, neighbor, winding, edge, exterior);
            Require(route.Count >= 4, "The edge has no measured exterior shoulder.");
            float2 tangent = math.normalize(neighbor - origin);
            var inside = new float2(-tangent.y, tangent.x) * ((dirt ? DirtLap : 2f) * winding);
            // At an acute fixed face, a full 2 m overlap can cross the
            // neighboring side. Keep the measured toe and shorten only the lap.
            float2 Lap(float2 anchor)
            {
                for (float factor = 1f; factor >= .125f; factor *= .5f)
                    if (InsideRing(outline, anchor + inside * factor)) return anchor + inside * factor;
                throw new InvalidOperationException("The shoulder cannot overlap the stock surface without reaching a neighboring edge.");
            }
            float2 first = Lap(route[0]), last = Lap(route[route.Count - 1]);
            var ring = new List<float2>(route.Count + 2) { first };
            ring.AddRange(route);
            ring.Add(last);
            Require(exterior.All(point => InsideRing(ring, point)), "The surface does not cover the measured shoulder.");
            var finish = new LandfillCornerFinish { Node = edge, Dirt = dirt };
            foreach (var point in ring) finish.Surface.Add(point);
            foreach (var point in route) finish.Fence.Add(point);
            return finish;
        }

        private static List<float2> ReadShoulderEnvelope(float2 origin, float2 neighbor, float sign, int edge,
            IReadOnlyList<float2> exterior, IReadOnlyList<int> exteriorEdges = null)
        {
            Require(exteriorEdges == null || exteriorEdges.Count == exterior.Count,
                "The preserved corner needs measured points for each shoulder.");
            float2 along = math.normalize(neighbor - origin);
            float2 outward = new float2(along.y, -along.x) * sign;
            var samples = new List<float2>();
            for (int i = 0; i < exterior.Count; i++)
            {
                if (exteriorEdges != null && exteriorEdges[i] != edge) continue;
                float2 span = exterior[i] - origin;
                samples.Add(new float2(math.dot(span, along), math.dot(span, outward)));
            }
            if (samples.Count == 0) return new List<float2>();

            const float clearance = 1.5f;
            float first = samples.Min(point => point.x) - clearance;
            float last = samples.Max(point => point.x) + clearance;
            Require(first > 0 && last < math.distance(neighbor, origin),
                $"The measured footprint for Edge {edge + 1} reaches past a stock edge anchor.");
            int bands = math.clamp((int)math.ceil((last - first) / 8f), 1, 12);
            float step = (last - first) / bands;
            var depths = new float[bands + 1];
            foreach (float2 point in samples)
            {
                int band = math.min(bands - 1, (int)math.floor((point.x - first) / step));
                // A band's deepest actual point bounds both ends of that band.
                float depth = point.y + clearance;
                depths[band] = math.max(depths[band], depth);
                depths[band + 1] = math.max(depths[band + 1], depth);
            }
            var toe = new List<float2>(bands + 3) { origin + along * first };
            for (int i = 0; i <= bands; i++)
            {
                float2 point = origin + along * (first + step * i) + outward * depths[i];
                if (math.distancesq(point, toe[toe.Count - 1]) > .0025f) toe.Add(point);
            }
            float2 end = origin + along * last;
            if (math.distancesq(end, toe[toe.Count - 1]) > .0025f) toe.Add(end);
            return toe;
        }

        internal static bool InsideRing(IReadOnlyList<float2> ring, float2 point)
        {
            bool inside = false;
            for (int i = 0, j = ring.Count - 1; i < ring.Count; j = i++)
            {
                float2 a = ring[i], b = ring[j];
                if ((a.y > point.y) != (b.y > point.y) &&
                    point.x < (b.x - a.x) * (point.y - a.y) / (b.y - a.y) + a.x)
                    inside = !inside;
            }
            return inside;
        }

        internal sealed class OutwardProfile
        {
            public double Crest, CrestHeight, CrestGrade, Toe, ToeHeight, ToeGrade, Grade, Upper, Lower, Cut;
            public double Run => Crest - Toe;

            public double Height(double distance)
            {
                if (distance <= Upper)
                    return CrestHeight - CrestGrade * distance - (Grade - CrestGrade) * distance * distance / (2 * Upper);
                double remaining = Run - distance;
                if (remaining <= Lower)
                    return ToeHeight + ToeGrade * remaining + (Grade - ToeGrade) * remaining * remaining / (2 * Lower);
                return CrestHeight - Upper * (CrestGrade + Grade) / 2 - Grade * (distance - Upper);
            }
        }

        internal static OutwardProfile FitOutwardProfile(Func<double, double> height, double grade, bool leastCut)
        {
            double crest = 0, top = 0;
            for (int point = 12; point <= 52; point += 4)
            {
                double y = height(point), near = height(point + 4), far = height(point + 8);
                double bankBase = height(point - 20);
                if (double.IsNaN(y + near + far + bankBase) ||
                    y - bankBase < 5 || Math.Abs(near - y) > .6 || Math.Abs(far - y) > .96) continue;
                bool rises = false;
                for (int bank = point - 16; bank <= point; bank += 4)
                    rises |= height(bank) - height(bank - 4) >= 1.8;
                if (!rises || double.IsNaN(height(point + 4))) continue;
                crest = point;
                top = y;
                break;
            }
            if (crest == 0) return null;
            double topGrade = Math.Max(0, (height(crest + 4) - top) / 4);
            OutwardProfile best = null;
            foreach (int upper in OutwardTransitions)
            foreach (int lower in OutwardTransitions)
            {
                double upperDrop = upper * (topGrade + grade) / 2;
                // The surveyed window extends 64 m beyond the anchors. Leave room
                // for the toe derivative and grid interpolation at its far edge.
                for (int position = -56; position < crest - upper - lower; position++)
                {
                    double lo = position, hi = position + 1;
                    if (!TryToe(lo, out double first, out _, out _) || !TryToe(hi, out double last, out _, out _) ||
                        first > 0 || last < 0) continue;
                    for (int step = 0; step < 15; step++)
                    {
                        double mid = (lo + hi) / 2;
                        if (!TryToe(mid, out double error, out _, out _) || error > 0) hi = mid;
                        else lo = mid;
                    }
                    double toe = (lo + hi) / 2;
                    if (!TryToe(toe, out _, out double toeHeight, out double toeGrade)) continue;
                    var candidate = new OutwardProfile { Crest = crest, CrestHeight = top, CrestGrade = topGrade,
                        Toe = toe, ToeHeight = toeHeight, ToeGrade = toeGrade, Grade = grade, Upper = upper, Lower = lower };
                    for (double distance = .25; distance < candidate.Run; distance += .25)
                        candidate.Cut = Math.Max(candidate.Cut, height(crest - distance) - candidate.Height(distance));
                    bool fits = candidate.Cut <= OutwardCutTolerance;
                    bool bestFits = best != null && best.Cut <= OutwardCutTolerance;
                    if (best == null || (leastCut ? candidate.Cut < best.Cut :
                        fits && (!bestFits || upper + lower < best.Upper + best.Lower) ||
                        !fits && !bestFits && candidate.Cut < best.Cut))
                        best = candidate;
                }

                bool TryToe(double position, out double error, out double ground, out double toeGrade)
                {
                    ground = height(position);
                    toeGrade = Math.Max(0, (ground - height(position - 4)) / 4);
                    double main = (top - ground - upperDrop - lower * (grade + toeGrade) / 2) / grade;
                    error = position + upper + main + lower - crest;
                    return main >= 0 && !double.IsNaN(error) && !double.IsInfinity(error);
                }
            }
            return best;
        }

        internal static (bool Fits, bool OnSlope, double Height, double Clearance) SampleOutwardProfiles(
            (double Station, OutwardProfile Fit)[] profiles, double station, double inset, double baseline)
        {
            int index = Array.FindIndex(profiles, section => section.Station > station);
            if (profiles.Length == 0) return default;
            if (index < 0 && profiles.Length >= 2 && Math.Abs(station - profiles[profiles.Length - 1].Station) < .001)
                index = profiles.Length - 1;
            if (index <= 0) return default;
            var left = profiles[index - 1];
            var right = profiles[index];
            if (left.Fit == null || right.Fit == null || left.Fit.Cut > OutwardCutTolerance || right.Fit.Cut > OutwardCutTolerance)
                return default;
            double t = (station - left.Station) / (right.Station - left.Station);
            double crest = Mix(left.Fit.Crest, right.Fit.Crest, t), toe = Mix(left.Fit.Toe, right.Fit.Toe, t);
            if (inset < toe || inset > crest) return (true, false, baseline, 0);
            double fraction = (crest - inset) / (crest - toe);
            return (true, true, Mix(left.Fit.Height(fraction * left.Fit.Run), right.Fit.Height(fraction * right.Fit.Run), t),
                Math.Min(crest - inset, inset - toe));
        }

        private static double Mix(double a, double b, double t) => a + (b - a) * t;
        internal static double SmoothOutward(double value)
        {
            double t = Math.Max(0, Math.Min(1, value));
            return t * t * (3 - 2 * t);
        }

        internal static Dictionary<int2, (float Height, int Units, int Edge, int EdgeUnits)> FitLive(ref TerrainHeightData terrain,
            float2[] outline, int node, LandfillPreparationDraft draft, out float2[] normals, out float2 cornerRuns, Action<string> log)
        {
            var native = terrain;
            return Fit(outline, node, draft, terrain.scale, terrain.offset, terrain.resolution.xz,
                point => TerrainUtils.SampleHeight(ref native, Position(point)), out normals, out cornerRuns, log);
        }

        internal static (int2 First, int2 Last) SampleBounds(float2[] outline, int node,
            LandfillPreparationDraft draft, float3 scale, float3 offset, int2 resolution)
        {
            int previous = (node + outline.Length - 1) % outline.Length;
            float2 origin = outline[node];
            float2 a = SampleEnd(previous, outline[previous]);
            float2 b = SampleEnd(node, outline[(node + 1) % outline.Length]);
            int2 first = math.max(1, (int2)math.round((math.min(origin, math.min(a, b)) - 64f + offset.xz) * scale.xz));
            int2 last = math.min(resolution - 2, (int2)math.round((math.max(origin, math.max(a, b)) + 64f + offset.xz) * scale.xz));
            Require(math.all(last > first), "The connected layout lies outside the terrain grid.");
            // Read a connected survey in bounded strips. This limit is for the CPU snapshot only.
            Require((long)(last.x - first.x + 1) * (last.y - first.y + 1) <= 262144,
                "This join needs more than 262,144 terrain samples. Shorten the two sections or grade them separately.");
            return (first, last);

            float2 SampleEnd(int edge, float2 neighbor)
            {
                float2 segment = neighbor - origin;
                LandfillPreparationSystem.ReadGradingEdgeRange(draft.Choices[edge * 3 + 2], math.length(segment),
                    out float from, out float to);
                return origin + math.normalizesafe(segment) * (to - from);
            }
        }

        internal static Dictionary<int2, (float Height, int Units, int Edge, int EdgeUnits)> Fit(
            float2[] outline, int node, LandfillPreparationDraft draft, float3 scale, float3 offset, int2 resolution,
            Func<float2, double> height, out float2[] normals, out float2 cornerRuns, Action<string> log = null,
            bool preserveCorner = false)
        {
            int previous = (node + outline.Length - 1) % outline.Length, next = (node + 1) % outline.Length;
            float2 origin = outline[node];
            var along = new[] { math.normalize(outline[previous] - origin), math.normalize(outline[next] - origin) };
            float winding = 0;
            for (int i = 0; i < outline.Length; i++)
                winding += Cross(outline[i] - origin, outline[(i + 1) % outline.Length] - origin);
            Require(math.abs(winding) > .1f, "The outward join needs a surveyed perimeter.");
            float sign = math.sign(winding);
            var bankInward = new[] { new float2(along[0].y, -along[0].x) * sign,
                new float2(-along[1].y, along[1].x) * sign };
            float2 inward = math.normalizesafe(bankInward[0] + bankInward[1]);
            float2 lateral = new float2(-inward.y, inward.x);
            double turn = Math.Acos(math.clamp(math.dot(bankInward[0], bankInward[1]), -1f, 1f));
            Require(preserveCorner || Cross(along[0], along[1]) * sign < -.001f,
                "This corner has no convex exterior turn to fill.");
            normals = bankInward.Select(value => -value).ToArray();
            var approvedLengths = new double[2];
            int[] edges = { previous, node };
            for (int side = 0; side < 2; side++)
            {
                int edge = edges[side];
                float length = math.distance(outline[edge], outline[(edge + 1) % outline.Length]);
                LandfillPreparationSystem.ReadGradingEdgeRange(draft.Choices[edge * 3 + 2], length, out float first, out float last);
                approvedLengths[side] = last - first;
            }
            var (firstPixel, lastPixel) = SampleBounds(outline, node, draft, scale, offset, resolution);
            double Grade(int edge) => 1d / LandfillPreparationSystem.DraftRatio(draft.Choices[edge * 3 + 1]);
            var banks = new (double Station, OutwardProfile Fit)[2][];
            var near = new OutwardProfile[2];
            var starts = new double[2];
            var ends = new double[2];
            for (int side = 0; side < 2; side++)
            {
                float2 tangent = along[side], normal = bankInward[side];
                double grade = Grade(edges[side]);
                int count = Math.Max(2, (int)Math.Ceiling(approvedLengths[side] / 4));
                banks[side] = Enumerable.Range(0, count).Select(index =>
                {
                    double station = (preserveCorner ? 12 : 4) + ProfileSpacing * index;
                    float2 centerline = origin + tangent * (float)station;
                    return (Station: station, Fit: FitOutwardProfile(distance => height(centerline + normal * (float)distance), grade, leastCut: false));
                }).ToArray();
                var measured = banks[side].Where(row => row.Fit != null && row.Fit.Cut <= OutwardCutTolerance).ToArray();
                Require(measured.Length >= 2, $"Edge {edges[side] + 1} has no measured outward shoulder.");
                if (preserveCorner)
                {
                    // Pick one measured stretch per edge. A gap within a shoulder must
                    // not be bridged merely because the corner was left unchanged.
                    var longest = (Start: 0d, End: 0d);
                    double start = 0, previousStation = 0;
                    foreach (var row in measured.Where(row => row.Station >= 20 && row.Station <= approvedLengths[side]))
                    {
                        if (row.Station - previousStation > ProfileSpacing) start = row.Station;
                        previousStation = row.Station;
                        if (row.Station - start > longest.End - longest.Start) longest = (start, row.Station);
                    }
                    Require(longest.End - longest.Start >= 12,
                        $"Edge {edges[side] + 1} lacks a continuous shoulder beyond the unchanged corner.");
                    starts[side] = longest.Start;
                    measured = measured.Where(row => row.Station >= longest.Start && row.Station <= longest.End).ToArray();
                    banks[side] = measured;
                }
                near[side] = measured.FirstOrDefault(row => row.Station <= approvedLengths[side]).Fit;
                ends[side] = Math.Min(approvedLengths[side], measured.Last().Station);
            }

            cornerRuns = default;
            var center = Array.Empty<(double Station, OutwardProfile Fit)>();
            var joinWidths = new double[2];
            double sideSign = Math.Sign(math.dot(along[0], lateral));
            if (!preserveCorner)
            {
                Require(near.All(profile => profile != null && profile.Toe < 0),
                    "Both banks need a surveyed crest and exterior toe within their approved sections.");
                cornerRuns = new float2((float)-near[0].Toe, (float)-near[1].Toe);
                // Check corresponding fractions AND equal offsets from the boundary.
                // Unequal crest setbacks can offset even two identical grade ratios.
                double farToe = Math.Max(-near[0].Toe, -near[1].Toe);
                double difference = 0;
                int steps = Math.Max(8, (int)Math.Ceiling(farToe / 2));
                for (int i = 0; i <= steps; i++)
                {
                    double t = i / (double)steps;
                    difference = Math.Max(difference, Math.Abs(near[0].Height(t * near[0].Run) -
                        near[1].Height(t * near[1].Run)));
                    double AtOffset(OutwardProfile p) => p.Height(Math.Max(0, Math.Min(p.Run, p.Crest + t * farToe)));
                    difference = Math.Max(difference, Math.Abs(AtOffset(near[0]) - AtOffset(near[1])));
                }
                // Smoothstep peaks at 1.5 times the average sideways gradient.
                double toeOffset = Math.Abs(near[0].Toe - near[1].Toe);
                double lateralSpan = 1.5 * Math.Max(toeOffset, difference / Math.Max(Grade(previous), Grade(node)));
                var minimumWidths = new double[2];
                for (int side = 0; side < 2; side++)
                {
                    // Allow for both the angle of the turn and the difference between crest elevations.
                    double setback = Math.Tan(turn / 2) * -near[side].Toe;
                    double heightRun = Math.Abs(near[0].CrestHeight - near[1].CrestHeight) / (2 * Grade(edges[side]));
                    joinWidths[side] = Math.Max(2 * ProfileSpacing, setback + heightRun);
                    Require(joinWidths[side] + ProfileSpacing <= ends[side] &&
                        joinWidths[side] <= 9 * ProfileSpacing,
                        $"The corner transition uses more surveyed length than Edge {edges[side] + 1} has available.");
                    minimumWidths[side] = joinWidths[side];
                    joinWidths[side] = Math.Max(joinWidths[side], Math.Min(lateralSpan / 2,
                        Math.Min(ends[side] - ProfileSpacing, 9 * ProfileSpacing)));
                }
                for (int attempt = 0; attempt < 2; attempt++)
                {
                int negativeSide = sideSign < 0 ? 0 : 1;
                int left = (int)Math.Ceiling(joinWidths[negativeSide] / ProfileSpacing) + 1;
                int right = (int)Math.Ceiling(joinWidths[1 - negativeSide] / ProfileSpacing) + 1;
                center = Enumerable.Range(-left, left + right + 1).Select(index =>
                {
                    double across = ProfileSpacing * index;
                    return (Station: across, Fit: FitOutwardProfile(
                        distance => height(origin + lateral * (float)across + inward * (float)distance),
                        JoinGrade(across), leastCut: true));
                }).Where(row => row.Fit != null && row.Fit.Cut <= OutwardCutTolerance).ToArray();
                if (center.Length >= 3 && center[0].Station < 0 && center[center.Length - 1].Station > 0 &&
                    center.Zip(center.Skip(1), (a, b) => b.Station - a.Station).All(gap => gap == ProfileSpacing)) break;
                Require(attempt == 0, "The corner is missing a continuous strip of crest-to-toe sections.");
                joinWidths = minimumWidths;
                }
                log?.Invoke(FormattableString.Invariant(
                    $"OUTWARD_LATERAL node={node + 1} heightDeltaM={difference:F2} reachDeltaM={toeOffset:F2} requestedM={lateralSpan:F2} fittedM={joinWidths.Sum():F2}"));
                log?.Invoke(FormattableString.Invariant(
                    $"OUTWARD_CORNER_GEOMETRY node={node + 1} angle={180 - turn * 180 / Math.PI:F2} crestsM={near[0].CrestHeight:F2}/{near[1].CrestHeight:F2} toesM={cornerRuns.x:F2}/{cornerRuns.y:F2} tieInsM={joinWidths[0]:F2}/{joinWidths[1]:F2}"));
            }

            double JoinGrade(double across)
            {
                double fraction = across * sideSign < 0
                    ? .5 + .5 * SmoothOutward(-across * sideSign / joinWidths[1])
                    : .5 - .5 * SmoothOutward(across * sideSign / joinWidths[0]);
                return Mix(Grade(previous), Grade(node), fraction);
            }

            var sampled = new List<(int2 Pixel, float2 Point, double Before, double After, double Weight, double Clearance, int Edge)>();
            var missing = new List<(int2 Pixel, float2 Point, double Before, double ReferenceHeight, double Weight,
                double Clearance, int Edge)>();
            int refitted = 0, retainedBankSamples = 0;
            for (int z = firstPixel.y; z <= lastPixel.y; z++)
            for (int x = firstPixel.x; x <= lastPixel.x; x++)
            {
                var pixel = new int2(x, z);
                float2 point = (float2)pixel / scale.xz - offset.xz;
                float2 fromOrigin = point - origin;
                double across = math.dot(fromOrigin, lateral);
                int side = Math.Sign(across) == Math.Sign(math.dot(along[0], lateral)) ? 0 : 1;
                double station = math.dot(fromOrigin, along[side]), before = height(point);
                if (double.IsNaN(before)) continue;
                double joinInset = math.dot(fromOrigin, inward);
                double bankInset = math.dot(fromOrigin, bankInward[side]);
                var join = SampleOutwardProfiles(center, across, joinInset, before);
                var bank = SampleOutwardProfiles(banks[side], station, bankInset, before);
                if (preserveCorner)
                {
                    if (!bank.OnSlope) continue;
                    if (bank.Height < before - OutwardCutTolerance)
                    {
                        bank = RefittedSample(banks[side], station, bankInset, along[side], bankInward[side],
                            Grade(edges[side]), leastCut: false, before);
                        if (!bank.OnSlope || bank.Height <= before)
                        {
                            // The existing bank already sits above the interpolated fill.
                            // Leave its height intact rather than cutting to that envelope.
                            retainedBankSamples++;
                            continue;
                        }
                    }
                    double shoulderTaper = SmoothOutward((station - starts[side]) / 16) *
                        SmoothOutward((ends[side] - station) / 24);
                    sampled.Add((pixel, point, before, before + (bank.Height - before) * shoulderTaper,
                        1, bank.Clearance, edges[side]));
                    continue;
                }
                double blend = joinWidths[side];
                double fringe = SmoothOutward((Math.Abs(across) - blend + ProfileSpacing) / ProfileSpacing);
                double weight = SmoothOutward((Math.Abs(across) - blend + 2 * ProfileSpacing) / (2 * ProfileSpacing)) *
                    (1 - (1 - fringe) * (1 - SmoothOutward((station - blend) / ProfileSpacing)));
                double taper = SmoothOutward((ends[side] - station) / 24);
                if (weight < 1 && !join.Fits || weight > 0 && taper > 0 && !bank.Fits)
                {
                    if (!join.OnSlope && !(bank.OnSlope && taper > 0)) continue;

                    // Evaluate the actual cross-section at this cell before treating a gap
                    // in the regularly spaced profiles as a gap in the terrain.
                    if (!join.Fits && weight < 1)
                        join = RefittedSample(center, across, joinInset, lateral, inward, JoinGrade(across), leastCut: true, before);
                    if (!bank.Fits && weight > 0 && taper > 0)
                        bank = RefittedSample(banks[side], station, bankInset, along[side], bankInward[side],
                            Grade(edges[side]), leastCut: false, before);
                    if (weight < 1 && !join.Fits || weight > 0 && taper > 0 && !bank.Fits)
                    {
                        missing.Add((pixel, point, before, join.Fits ? join.Height : bank.Height, weight,
                            join.Clearance, edges[side]));
                        continue;
                    }
                    refitted++;
                }
                if (!join.OnSlope && !bank.OnSlope) continue;
                double target = before + ((join.Fits ? join.Height : before) - before) * (1 - weight) +
                    ((bank.Fits ? bank.Height : before) - before) * weight * taper;
                sampled.Add((pixel, point, before, target, weight, join.Clearance, edges[side]));
            }
            int interpolated = 0;
            if (missing.Count > 0)
            {
                // Close a one-cell hole only when directly surveyed targets surround it.
                // A recovered cell cannot be used to extend recovery into a larger gap.
                var measured = sampled.ToDictionary(row => row.Pixel);
                foreach (var cell in missing)
                {
                    double sum = 0;
                    int directions = 0;
                    AddDirection(new int2(1, 0), 1 / scale.x);
                    AddDirection(new int2(0, 1), 1 / scale.z);
                    if (directions == 0)
                    {
                        double diagonal = math.length(1f / scale.xz);
                        AddDirection(new int2(1, 1), diagonal);
                        AddDirection(new int2(1, -1), diagonal);
                    }
                    if (directions == 0)
                    {
                        // At the feathered edge the missing neighbor may be outside
                        // the fill. Use the other measured plane only for a single
                        // boundary sample bracketed by surveyed fill and native ground.
                        if (missing.Count != 1 || !math.all(math.isfinite(cell.Point)) ||
                            double.IsNaN(cell.ReferenceHeight) || double.IsInfinity(cell.ReferenceHeight)) continue;
                        foreach (var axis in new[] {new int2(1,0), new int2(-1,0), new int2(0,1), new int2(0,-1)})
                        {
                            if (!measured.TryGetValue(cell.Pixel + axis, out var neighbor) ||
                                measured.ContainsKey(cell.Pixel - axis) || neighbor.Edge != cell.Edge) continue;
                            float2 offsetPoint = (float2)axis / scale.xz;
                            double ground = height(cell.Point - offsetPoint);
                            if (double.IsNaN(ground) || double.IsInfinity(ground)) continue;
                            double limit = math.length(offsetPoint) * Math.Max(JoinGrade(math.dot(cell.Point - origin, lateral)),
                                Grade(cell.Edge)) + OutwardCutTolerance;
                            double target = Math.Max(cell.Before, Math.Min(cell.ReferenceHeight, (ground + neighbor.After) * .5));
                            if (Math.Abs(target-ground) > limit || Math.Abs(target-neighbor.After) > limit ||
                                Math.Abs(target-cell.ReferenceHeight) > limit) continue;
                            sum += target;
                            directions++;
                        }
                    }
                    if (directions == 0) continue;
                    sampled.Add((cell.Pixel, cell.Point, cell.Before, sum / directions, cell.Weight, cell.Clearance, cell.Edge));
                    interpolated++;

                    void AddDirection(int2 step, double spacing)
                    {
                        if (!measured.TryGetValue(cell.Pixel - step, out var first) ||
                            !measured.TryGetValue(cell.Pixel + step, out var last)) return;
                        if (first.Edge != cell.Edge || last.Edge != cell.Edge) return;
                        double target = (first.After + last.After) / 2;
                        double heightLimit = spacing * Math.Max(JoinGrade(math.dot(cell.Point - origin, lateral)), Grade(cell.Edge)) + OutwardCutTolerance;
                        if (target < cell.Before - OutwardCutTolerance || Math.Abs(target - cell.ReferenceHeight) > heightLimit ||
                            Math.Abs(first.After - target) > heightLimit) return;
                        sum += target;
                        directions++;
                    }
                }
            }
            int unmeasured = missing.Count - interpolated;
            log?.Invoke(FormattableString.Invariant(
                $"OUTWARD_CORNER_SAMPLES node={node + 1} refitted={refitted} interpolated={interpolated} unresolved={unmeasured} retainedBankSamples={retainedBankSamples}"));
            Require(unmeasured == 0, $"The timed corner approach has {unmeasured} samples without a matching crest or toe.");

            (bool Fits, bool OnSlope, double Height, double Clearance) RefittedSample(
                (double Station, OutwardProfile Fit)[] rows, double station, double inset, float2 tangent,
                float2 normal, double grade, bool leastCut, double before)
            {
                if (!rows.Any(row => Math.Abs(row.Station - station) <= ProfileSpacing &&
                    row.Fit != null && row.Fit.Cut <= OutwardCutTolerance)) return default;
                float2 centerline = origin + tangent * (float)station;
                var profile = FitOutwardProfile(distance => height(centerline + normal * (float)distance), grade, leastCut);
                if (profile == null || profile.Cut > OutwardCutTolerance) return default;
                if (inset < profile.Toe || inset > profile.Crest) return (true, false, before, 0);
                return (true, true, profile.Height(profile.Crest - inset),
                    Math.Min(profile.Crest - inset, inset - profile.Toe));
            }

            // Fill only. Preserve high spots locally instead of lifting an entire join
            // around the centroid of potentially distant outliers. Zero-fill pixels
            // contribute neither soil nor writes to the terrain undo record.
            var low = sampled.Where(row => row.After < row.Before - OutwardCutTolerance).ToArray();
            if (low.Length > 0)
                log?.Invoke(FormattableString.Invariant(
                    $"OUTWARD_BANK_PRESERVED node={node + 1} count={low.Length} maxM={low.Max(row => row.Before - row.After):F3}"));
            if (!preserveCorner)
            {
                // Feather only the measured outward fill. Never lower existing
                // terrain or extend the approved write set. Quote the final heights.
                var targets = sampled.ToDictionary(r => r.Pixel, r => Math.Max(r.Before, r.After));
                var directions = new[] { new int2(1,0), new int2(0,1) };
                int blended = 0;
                for (int i = 0; i < sampled.Count; i++)
                {
                    var row = sampled[i];
                    if (row.Weight >= 1 || row.After-row.Before <= OutwardCutTolerance) continue;
                    double correction = 0;
                    foreach (var axis in directions)
                        if (targets.TryGetValue(row.Pixel-axis, out double a) &&
                            targets.TryGetValue(row.Pixel+axis, out double b))
                            correction += ((a+b)*.5-row.After)*.25;
                    double lift = Math.Min(.5,correction)*(1-row.Weight);
                    if (lift <= 0) continue;
                    row.After += lift;
                    sampled[i] = row;
                    blended++;
                }
                log?.Invoke($"OUTWARD_JOIN_BLEND node={node+1} raisedCells={blended}");
            }
            var result = sampled.Where(row => row.After - row.Before > OutwardCutTolerance)
                .ToDictionary(row => row.Pixel, row =>
                {
                    int units = (int)Math.Round((row.After - row.Before) * scale.y);
                    return ((float)row.Before, units, row.Edge, (int)Math.Round(units * row.Weight));
                });
            Require(result.Count > 0 && result.Values.All(row => row.Item2 > 0), "The surveyed shoulders have no graded fill.");
            if (preserveCorner)
                Require(edges.All(edge => result.Values.Any(cell => cell.Edge == edge)),
                    "Both shoulders need measurable fill outside the unchanged corner.");
            log?.Invoke(FormattableString.Invariant(
                $"AUTOMATIC_OUTWARD_FIT node={node + 1} preserveCorner={preserveCorner} sections={center.Length} edges={previous + 1}/{node + 1} shoulderStartsM={starts[0]:F2}/{starts[1]:F2} shoulderEndsM={ends[0]:F2}/{ends[1]:F2} cells={result.Count}"));
            return result;
        }
    }
}
