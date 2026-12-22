using System;
using System.Collections.Generic;
using System.Linq;
using Colossal.Mathematics;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace LANDFILLLIFECYCLE
{
    internal sealed class LandfillOutwardTerrainPatch
    {
        internal const int MaximumSamples = 8000;
        internal readonly int2 Min, Size;
        internal readonly ushort[] Before, After;

        internal LandfillOutwardTerrainPatch(TerrainSystem system, TerrainHeightData terrain, LandfillOutwardGradeCell[] cells,
            bool restore = false, ushort[] baseline = null)
        {
            if (!terrain.isCreated || cells.Length == 0) throw new InvalidOperationException("The saved terrain patch is unavailable.");
            Min = cells[0].Pixel;
            int2 max = Min;
            foreach (var cell in cells)
            {
                if (math.any(cell.Pixel < 1) || math.any(cell.Pixel >= terrain.resolution.xz - 1))
                    throw new InvalidOperationException("A saved terrain sample leaves the native terrain grid.");
                Min = math.min(Min, cell.Pixel);
                max = math.max(max, cell.Pixel);
            }
            Size = max - Min + 1;
            if ((long)Size.x * Size.y > MaximumSamples) throw new InvalidOperationException("The terrain patch exceeds the safe sample budget.");
            Before = baseline ?? ReadBase(system, Min, Size);
            if (Before.Length != Size.x * Size.y) throw new InvalidOperationException("The terrain readback does not match the patch.");
            After = (ushort[])Before.Clone();
            foreach (var cell in cells)
            {
                int2 local = cell.Pixel - Min;
                int index = local.y * Size.x + local.x;
                if (restore)
                {
                    if (Before[index] != cell.RawBefore && Before[index] != cell.RawBefore + cell.Units)
                        throw new InvalidOperationException($"Another edit changed terrain sample ({cell.Pixel.x}, {cell.Pixel.y}) during the interrupted operation.");
                    Before[index] = cell.RawBefore;
                    continue;
                }
                if (Before[index] != cell.RawBefore || After[index] != Before[index])
                    throw new InvalidOperationException("The saved grade no longer matches the sampled terrain.");
                long height = (long)cell.RawBefore + cell.Units;
                if (height < 0 || height > ushort.MaxValue)
                    throw new InvalidOperationException("A saved terrain sample exceeds the native height range.");
                After[index] = (ushort)height;
            }
        }

        private const int TileSide = 32;

        internal static LandfillOutwardGradeCell[][] Partition(IEnumerable<LandfillOutwardGradeCell> cells) =>
            cells.GroupBy(cell => cell.Pixel / TileSide)
                .OrderBy(tile => tile.Key.y).ThenBy(tile => tile.Key.x)
                .Select(tile => tile.OrderBy(cell => cell.Pixel.y).ThenBy(cell => cell.Pixel.x).ToArray()).ToArray();

        internal static (int2 First, int2 Size) BoundsOf(LandfillOutwardGradeCell[] cells)
        {
            int2 low = cells[0].Pixel, high = low;
            foreach (var cell in cells)
            {
                low = math.min(low, cell.Pixel);
                high = math.max(high, cell.Pixel);
            }
            return (low, high - low + 1);
        }

        internal static Dictionary<int2, ushort> ReadCells(TerrainSystem system, IEnumerable<int2> pixels)
        {
            var result = new Dictionary<int2, ushort>();
            var tiles = Partition(pixels.Select(pixel => new LandfillOutwardGradeCell { Pixel = pixel }));
            // Queue a bounded batch before waiting, instead of stalling the GPU for every tile.
            var requests = new AsyncGPUReadbackRequest[16];
            for (int start = 0; start < tiles.Length; start += requests.Length)
            {
                int count = math.min(requests.Length, tiles.Length - start);
                for (int i = 0; i < count; i++)
                {
                    var bounds = BoundsOf(tiles[start + i]);
                    requests[i] = RequestBase(system, bounds.First, bounds.Size);
                }
                for (int i = 0; i < count; i++)
                {
                    var cells = tiles[start + i];
                    var (first, size) = BoundsOf(cells);
                    if (!requests[i].done) requests[i].WaitForCompletion();
                    var raw = ReadCompleted(requests[i], size);
                    foreach (var cell in cells)
                    {
                        int2 local = cell.Pixel - first;
                        result.Add(cell.Pixel, raw[local.y * size.x + local.x]);
                    }
                }
            }
            return result;
        }

        internal static ushort[] ReadCompleted(AsyncGPUReadbackRequest request, int2 size)
        {
            if (!request.done || request.hasError || request.GetData<ushort>().Length != size.x * size.y)
                throw new InvalidOperationException("The native base-terrain readback failed.");
            return request.GetData<ushort>().ToArray();
        }

        internal static AsyncGPUReadbackRequest RequestBase(TerrainSystem system, int2 first, int2 size)
        {
            var heightmap = system.heightmap;
            if (heightmap == null || heightmap.graphicsFormat != GraphicsFormat.R16_UNorm ||
                !SystemInfo.supportsAsyncGPUReadback || math.any(first < 0) || math.any(size < 1) ||
                first.x + size.x > heightmap.width || first.y + size.y > heightmap.height ||
                (long)size.x * size.y > MaximumSamples)
                throw new InvalidOperationException("Bounded native base-terrain readback is unavailable.");
            return AsyncGPUReadback.Request(heightmap, 0, first.x, size.x, first.y, size.y, 0, 1);
        }

        internal static ushort[] ReadBase(TerrainSystem system, int2 first, int2 size)
        {
            var request = RequestBase(system, first, size);
            request.WaitForCompletion();
            if (request.hasError || request.GetData<ushort>().Length != size.x * size.y)
                throw new InvalidOperationException("The native base-terrain readback failed.");
            return request.GetData<ushort>().ToArray();
        }

        internal Texture2D Write(TerrainSystem system, WaterSystem water, bool graded)
        {
            if ((SystemInfo.copyTextureSupport & CopyTextureSupport.TextureToRT) == 0)
                throw new InvalidOperationException("The game cannot copy a bounded height patch on this graphics device.");
            var terrain = system.GetHeightData(waitForPending: true);
            var bounds = new Bounds2(((float2)Min - .5f) / terrain.scale.xz - terrain.offset.xz,
                ((float2)(Min + Size) - .5f) / terrain.scale.xz - terrain.offset.xz);
            var texture = new Texture2D(Size.x, Size.y, GraphicsFormat.R16_UNorm, TextureCreationFlags.None);
            texture.SetPixelData(graded ? After : Before, 0);
            texture.Apply(false, false);
            water.TerrainWillChangeFromBrush(bounds);
            Graphics.CopyTexture(texture, 0, 0, 0, 0, Size.x, Size.y, system.heightmap, 0, 0, Min.x, Min.y);
            system.OnAreaChanged(in bounds);
            system.UpdateMinMax(default, bounds);
            return texture;
        }
    }

    internal sealed class LandfillOutwardFenceRoute
    {
        internal Entity Incoming, Outgoing;
        internal Bezier4x3 IncomingCurve, OutgoingCurve;
        internal readonly List<Bezier4x3> Spans = new();
        // Keep the low half available for native lanes and the timed stock replacements.
        internal const int FirstReplacementNode = 32768;
        internal int FirstPathNode;
        internal int FirstShoulderSpan, LastFlankStart;

        internal static LandfillOutwardFenceRoute Read(EntityManager manager, Entity area, float2[] outline, LandfillCornerFinish finish,
            bool singleShoulder = false, int minimumPathNode = FirstReplacementNode, bool sharedStart=false, bool sharedEnd=false,
            int spanBudget=216)
        {
            if (!manager.HasBuffer<Game.Net.SubLane>(area) || !manager.HasComponent<PrefabRef>(area) ||
                manager.HasBuffer<LandfillCornerFenceHold>(area))
                throw new InvalidOperationException("The landfill has no unmodified native fence to anchor this grade.");
            Entity areaPrefab = manager.GetComponentData<PrefabRef>(area).m_Prefab;
            if (!manager.HasComponent<EnclosedAreaData>(areaPrefab))
                throw new InvalidOperationException("The surveyed area has no native border fence prefab.");
            Entity border = manager.GetComponentData<EnclosedAreaData>(areaPrefab).m_BorderLanePrefab;
            if (!manager.HasComponent<UtilityLaneData>(border) ||
                manager.GetComponentData<UtilityLaneData>(border).m_UtilityTypes != UtilityTypes.Fence)
                throw new InvalidOperationException("The surveyed area has no supported stock fence.");

            var lanes = manager.GetBuffer<Game.Net.SubLane>(area, true);
            var occupied = new HashSet<int>();
            foreach (var link in lanes)
            {
                if (!manager.HasComponent<Lane>(link.m_SubLane)) continue;
                var lane = manager.GetComponentData<Lane>(link.m_SubLane);
                occupied.Add(lane.m_StartNode.GetLaneIndex());
                occupied.Add(lane.m_MiddleNode.GetLaneIndex());
                occupied.Add(lane.m_EndNode.GetLaneIndex());
            }

            float2 origin = outline[finish.Node];
            int previous = (finish.Node + outline.Length - 1) % outline.Length;
            int next = (finish.Node + 1) % outline.Length;
            var startAnchor=sharedStart ? math.lerp(origin,outline[next],.02f) : finish.Fence[0];
            var endAnchor=sharedEnd ? math.lerp(origin,outline[next],.98f) : finish.Fence[finish.Fence.Length-1];
            var incoming = Anchor(outline[singleShoulder ? next : previous], startAnchor);
            var outgoing = Anchor(outline[next], endAnchor);
            bool Reaches(Bezier4x3 c,float2 p) => math.min(math.distance(c.a.xz,p),math.distance(c.d.xz,p)) < .2f;
            if(sharedStart && !Reaches(incoming.Curve,origin) || sharedEnd && !Reaches(outgoing.Curve,outline[next]))
                throw new InvalidOperationException("The corner reaches a stock access gap.");
            if (singleShoulder != (incoming.Entity == outgoing.Entity))
                throw new InvalidOperationException(singleShoulder
                    ? "The outward section crosses a stock fence gap. Use one clear subsection."
                    : "The grade needs two distinct stock fence anchors.");
            if (singleShoulder)
                for (int step = 1; step < 8; step++)
                {
                    float fraction = step / 8f;
                    float2 expected = math.lerp(startAnchor,endAnchor,fraction);
                    if (MathUtils.Distance(incoming.Curve.xz, expected, out _) > .20f)
                        throw new InvalidOperationException("The stock fence bends away between the two shoulder anchors.");
                }
            var route = new LandfillOutwardFenceRoute { Incoming = incoming.Entity, Outgoing = outgoing.Entity,
                IncomingCurve = incoming.Curve, OutgoingCurve = outgoing.Curve };
            if (singleShoulder) incoming.AtStart = !incoming.AtStart;
            var first = Flank(incoming, true);
            var last = Flank(outgoing, false);
            if(!sharedStart) AddFlank(first, true);
            route.FirstShoulderSpan = route.Spans.Count;
            float3 from = first.d;
            if(sharedStart) from.xz=finish.Fence[0];
            foreach (float2 point in finish.Fence)
            {
                var to = new float3(point.x, from.y, point.y);
                if (math.distancesq(from.xz, point) > .000025f)
                    route.Spans.Add(new Bezier4x3(from, math.lerp(from, to, 1f / 3), math.lerp(from, to, 2f / 3), to));
                from = to;
            }
            if (!sharedEnd && math.distancesq(from.xz, last.a.xz) > .000025f)
                route.Spans.Add(new Bezier4x3(from, math.lerp(from, last.a, 1f / 3), math.lerp(from, last.a, 2f / 3), last.a));
            route.LastFlankStart = route.Spans.Count;
            if(!sharedEnd) AddFlank(last, false);
            // A shoulder return can cross the whole bank in one straight run.
            // Sample it as short spans before reserving path nodes. Keep every
            // original turn and both access endpoints even at the storage limit.
            while (route.Spans.Count < spanBudget)
            {
                int longest = -1;
                float limitSq = 2.4f * 2.4f;
                for (int k = route.FirstShoulderSpan; k < route.LastFlankStart; k++)
                {
                    var line = route.Spans[k];
                    float sq = math.distancesq(line.a.xz, line.d.xz);
                    if (sq <= limitSq) continue;
                    longest = k;
                    limitSq = sq;
                }
                if (longest < 0) break;
                var whole = route.Spans[longest];
                route.Spans[longest] = MathUtils.Cut(whole, new Bounds1(0f, .5f));
                route.Spans.Insert(longest + 1, MathUtils.Cut(whole, new Bounds1(.5f, 1f)));
                route.LastFlankStart++;
            }
            if (route.Spans.Count > new LandfillCornerFenceHold().Replacements.Capacity)
                throw new InvalidOperationException("The replacement fence exceeds the safe span budget.");
            int needed = route.Spans.Count * 3;
            // Restart immediately after a collision. Striding by a whole route skips valid gaps.
            int firstNode = minimumPathNode;
            for (int node = minimumPathNode; node < ushort.MaxValue; node++)
            {
                if (occupied.Contains(node)) { firstNode = node + 1; continue; }
                if (node - firstNode + 1 < needed) continue;
                route.FirstPathNode = firstNode;
                return route;
            }
            throw new InvalidOperationException("There is no free path-node range for the replacement fence.");

            void AddFlank(Bezier4x3 curve, bool incomingSide)
            {
                float length = math.distance(curve.a.xz, curve.d.xz);
                if (length <= 3.5f)
                {
                    route.Spans.Add(curve);
                    return;
                }
                float share = math.min(1, 140f / length);
                float start = incomingSide ? 1f - share : 0f;
                float end = incomingSide ? 1f : share;
                if (start > 0) route.Spans.Add(MathUtils.Cut(curve, new Bounds1(0, start)));
                // Short returns on either side of the shoulder can cross the
                // original bank at a sharp angle. Bound their combined budget.
                int pieces = math.min(56,(int)math.ceil(length * share / 2.1f));
                // Concentrate shorter spans at the tie-in where the stock
                // line crosses the newly graded bank. Preserve the full curve.
                float Parameter(int i)
                {
                    float t=(float)i/pieces;
                    float bias=math.min(.48f, math.max(0,1f-1.10f*pieces/(length*share)));
                    t+=(incomingSide?bias:-bias)*t*(1f-t);
                    return math.lerp(start,end,t);
                }
                for (int i = 0; i < pieces; i++)
                    route.Spans.Add(MathUtils.Cut(curve, new Bounds1(Parameter(i),Parameter(i+1))));
                if (end < 1) route.Spans.Add(MathUtils.Cut(curve, new Bounds1(end, 1)));
            }

            (Entity Entity, Bezier4x3 Curve, float Station, bool AtStart) Anchor(float2 neighbor, float2 end)
            {
                float2 direction = math.normalizesafe(neighbor - origin);
                float length = math.distance(origin, neighbor);
                float offset = math.dot(end - origin, direction);
                if (offset <= .05f || offset >= length - .05f)
                    throw new InvalidOperationException("The new fence reaches past the stock fence anchor.");
                float2 point = origin + direction * offset;
                (Entity, Bezier4x3, float, bool) match = default;
                foreach (var link in lanes)
                {
                    Entity entity = link.m_SubLane;
                    if (!manager.Exists(entity) || manager.HasComponent<Deleted>(entity) ||
                        manager.HasComponent<Temp>(entity) || manager.HasComponent<Overridden>(entity) ||
                        !manager.HasComponent<Game.Net.SecondaryLane>(entity) || !manager.HasComponent<AreaLane>(entity) ||
                        !manager.HasComponent<Game.Net.UtilityLane>(entity) || manager.HasComponent<Game.Net.ConnectionLane>(entity) ||
                        !manager.HasComponent<Owner>(entity) || manager.GetComponentData<Owner>(entity).m_Owner != area ||
                        !manager.HasComponent<PrefabRef>(entity) || manager.GetComponentData<PrefabRef>(entity).m_Prefab != border ||
                        !manager.HasComponent<Curve>(entity) || !manager.HasComponent<Lane>(entity) ||
                        manager.HasBuffer<CutRange>(entity) && manager.GetBuffer<CutRange>(entity, true).Length != 0) continue;
                    var curve = manager.GetComponentData<Curve>(entity).m_Bezier;
                    float start = math.distance(origin, curve.a.xz), endDistance = math.distance(origin, curve.d.xz);
                    if ((!singleShoulder && math.min(start, endDistance) > .20f) ||
                        MathUtils.Distance(curve.xz, point, out float t) > .20f ||
                        t <= .001f || t >= .999f) continue;
                    if (match.Item1 != Entity.Null) throw new InvalidOperationException("The stock fence anchor is ambiguous.");
                    match = (entity, curve, t, start < endDistance);
                }
                if (match.Item1 == Entity.Null)
                    throw new InvalidOperationException("The replacement fence cannot attach without crossing a stock gap or access lane.");
                return match;
            }
        }

        internal static List<LandfillOutwardFenceRoute> ReadSubsections(EntityManager manager, Entity area,
            float2[] outline, IReadOnlyList<LandfillCornerFinish> pieces)
        {
            var routes = new List<LandfillOutwardFenceRoute>();
            int firstNode = FirstReplacementNode;
            // A run with a join at both ends needs one record for each native lane.
            // Split only at identical off-lot points. Keep each underlying stock curve
            // for restoration, and suppress flanks only on the joined side.
            bool Meets(LandfillCornerFinish a,LandfillCornerFinish b) =>
                (a.Node+1)%outline.Length==b.Node &&
                math.distancesq(a.Fence[a.Fence.Length-1],b.Fence[0])<.000001f &&
                math.distancesq(b.Fence[0],outline[b.Node])>=1f;
            if(pieces.Any(p=>pieces.Any(a=>Meets(a,p)) && pieces.Any(b=>Meets(p,b))))
            {
                int budget=math.min(216, (ushort.MaxValue-firstNode)/(3*pieces.Count));
                var lanes=new HashSet<Entity>();
                foreach(var p in pieces)
                {
                    bool sharedStart=pieces.Any(a=>Meets(a,p)), sharedEnd=pieces.Any(b=>Meets(p,b));
                    var route=Read(manager,area,outline,p,true,firstNode,sharedStart,sharedEnd,budget);
                    if(!lanes.Add(route.Incoming))
                        throw new InvalidOperationException("A connected fence would cross a second subsection on this lane.");
                    firstNode=route.FirstPathNode+route.Spans.Count*3;
                    routes.Add(route);
                }
                return routes;
            }
            // Two separately recorded surfaces can share a single outer fence.
            // Match only an exact shared, off-boundary endpoint at adjacent edges.
            var paired = new HashSet<int>();
            for (int i = 0; i < pieces.Count; i++)
            for (int j = 0; j < pieces.Count; j++)
            {
                if (i == j || paired.Contains(i) || paired.Contains(j)) continue;
                var a = pieces[i];
                var b = pieces[j];
                if ((a.Node+1)%outline.Length != b.Node ||
                    math.distancesq(a.Fence[a.Fence.Length-1],b.Fence[0]) > .000001f ||
                    math.distancesq(b.Fence[0],outline[b.Node]) < 1f) continue;
                var joined = a;
                joined.Node = b.Node;
                if (a.Fence.Length + b.Fence.Length - 1 > joined.Fence.Capacity)
                    throw new InvalidOperationException("The joined fence has too many turns.");
                for (int k = 1; k < b.Fence.Length; k++) joined.Fence.Add(b.Fence[k]);
                var connected = Read(manager,area,outline,joined,minimumPathNode:firstNode);
                firstNode = connected.FirstPathNode + connected.Spans.Count * 3;
                routes.Add(connected);
                paired.Add(i);
                paired.Add(j);
            }
            var groups = pieces.Where((_,i) => !paired.Contains(i)).GroupBy(piece => Read(manager, area, outline, piece, singleShoulder: true).Incoming);
            foreach (var group in groups)
            {
                var first = group.First();
                float2 origin = outline[first.Node];
                float2 tangent = math.normalize(outline[(first.Node + 1) % outline.Length] - origin);
                var ordered = group.OrderBy(piece => math.dot(piece.Fence[0] - origin, tangent));
                var composite = first;
                composite.Fence.Clear();
                foreach (var piece in ordered)
                {
                    if (composite.Fence.Length > 0 &&
                        math.dot(piece.Fence[0] - composite.Fence[composite.Fence.Length - 1], tangent) <= .05f)
                        throw new InvalidOperationException("The replacement fence routes overlap between subsections.");
                    foreach (var p in piece.Fence)
                    {
                        if (composite.Fence.Length == composite.Fence.Capacity)
                            throw new InvalidOperationException("This native fence lane needs more replacement points than its save format supports.");
                        composite.Fence.Add(p);
                    }
                }
                var route = Read(manager, area, outline, composite, singleShoulder: true, minimumPathNode: firstNode);
                firstNode = route.FirstPathNode + route.Spans.Count * 3;
                routes.Add(route);
            }
            return routes;
        }

        private static Bezier4x3 Flank((Entity Entity, Bezier4x3 Curve, float Station, bool AtStart) anchor, bool toward)
        {
            var curve = MathUtils.Cut(anchor.Curve, anchor.AtStart
                ? new Bounds1(anchor.Station, 1f) : new Bounds1(0f, anchor.Station));
            return anchor.AtStart == toward ? new Bezier4x3(curve.d, curve.c, curve.b, curve.a) : curve;
        }
    }
}
