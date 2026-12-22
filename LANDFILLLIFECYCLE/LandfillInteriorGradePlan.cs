using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Game.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    public sealed partial class LandfillPreparationSystem
    {
        // Evaluate the final composed grid and the live terrain with the same
        // neighbourhood and depth rules. Never relax the post-build check.
        internal static string MixedBankIssue(HashSet<int2> soil,HashSet<int2> waste,float2[] ring,int2 resolution,
            Func<int2,float2> Point,Func<int2,float> Height,string phase)
        {
            var axes=new[]{new int2(1,0),new int2(0,1),new int2(1,1),new int2(1,-1)};
            var lows=new Dictionary<int2,float>();
            int samples=0;
            foreach(var a in soil)
            foreach(var axis in axes)
            for(int r=1;r<=2;r++)
            for(int sign=-1;sign<=1;sign+=2){
                var mid=a+axis*(sign*r);
                var b=mid+axis*(sign*r);
                if(math.any(b<1)||math.any(b>=resolution-1)||waste.Contains(mid))continue;
                if(!soil.Contains(b)&&!waste.Contains(b)&&!LandfillOutwardCornerGrade.InsideRing(ring,Point(b)))continue;
                if(!soil.Contains(mid)&&!LandfillOutwardCornerGrade.InsideRing(ring,Point(mid)))continue;
                samples++;
                float depth=math.min(Height(a),Height(b))-Height(mid);
                if(depth>2f)lows[mid]=lows.TryGetValue(mid,out float prior)?math.max(depth,prior):depth;
            }
            // Reject connected troughs, not isolated survey noise.
            var line=lows.Where(k=>axes.Any(d=>lows.ContainsKey(k.Key+d)||lows.ContainsKey(k.Key-d)))
                .OrderByDescending(k=>k.Value).FirstOrDefault();
            Mod.log.Info($"MIXED_BANK_CHECK phase={phase} samples={samples} lowCells={lows.Count} deepestLineM={line.Value:F2} at={Point(line.Key)}");
            if(samples==0)return "No soil transition could be checked. Try another grading plan or retain the existing slopes.";
            if(line.Value==0)return "";
            var where=Point(line.Key);
            int edge=0;
            float best=float.MaxValue;
            for(int i=0;i<ring.Length;i++){
                var side=ring[(i+1)%ring.Length]-ring[i];
                float t=math.saturate(math.dot(where-ring[i],side)/math.max(.0001f,math.lengthsq(side)));
                float distance=math.distancesq(where,ring[i]+t*side);
                if(distance<best){best=distance;edge=i+1;}
            }
            return $"Near edge {edge}, the ground dips {line.Value:F1} m between the soil and landfill. Change the adjoining slopes or skip grading to keep the existing terrain.";
        }

        private static string CheckProposedBank(LandfillOutwardGradeCell[] cells,float2[] ring,
            List<LandfillCornerFinish> faces,TerrainHeightData grid)
        {
            var dirt=new HashSet<int>(faces.Where(f=>f.Dirt).Select(f=>f.Node+1));
            var soil=new HashSet<int2>();
            var waste=new HashSet<int2>();
            var heights=new Dictionary<int2,float>(cells.Length);
            foreach(var c in cells){
                int op=c.Operation;
                bool bank=op>0?dirt.Contains(op):op<0&&(dirt.Contains(-op)||dirt.Contains(op==-1?ring.Length:-op-1));
                (bank?soil:waste).Add(c.Pixel);
                heights[c.Pixel]=c.Height+c.Units/grid.scale.y;
            }
            float2 Point(int2 k)=>(float2)k/grid.scale.xz-grid.offset.xz;
            float Height(int2 k){
                if(heights.TryGetValue(k,out float h))return h;
                var p=Point(k);
                return heights[k]=TerrainUtils.SampleHeight(ref grid,new float3(p.x,0,p.y));
            }
            return MixedBankIssue(soil,waste,ring,grid.resolution.xz,Point,Height,"design");
        }

        internal static bool UsesInteriorGrade(LandfillPreparationDraft draft)
        {
            bool inward = false;
            for (int i = 0; i < draft.Choices.Length; i += 3)
            {
                if (draft.Choices[i] == 0) continue;
                if (draft.Choices[i] != 3 || DraftRatio(draft.Choices[i + 1]) < 2) return false;
                inward = true;
            }
            return inward;
        }

        internal bool HasInteriorGrade(Entity site) =>
            EntityManager.HasComponent<LandfillPreparationDraft>(site) &&
            UsesInteriorGrade(EntityManager.GetComponentData<LandfillPreparationDraft>(site));

        internal static int MixedShoulderEdge(LandfillPreparationDraft draft)
        {
            int shoulder = -1;
            for (int edge = 0; edge < draft.Choices.Length / 3; edge++)
            {
                int choice = edge * 3;
                int treatment = draft.Choices[choice];
                if (treatment == 0) continue;
                if (DraftRatio(draft.Choices[choice + 1]) < 2) return -1;
                if (treatment == 3) continue;
                if ((treatment == 2 || treatment == 4) && shoulder < 0) shoulder = edge;
                else return -1;
            }
            return shoulder;
        }

        internal int MixedShoulderEdge(Entity site) => EntityManager.HasComponent<LandfillPreparationDraft>(site)
            ? RecordedShoulderEdge(EntityManager.GetComponentData<LandfillPreparationDraft>(site),
                EntityManager.HasBuffer<LandfillGradingSubsection>(site)) : -1;

        internal static int RecordedShoulderEdge(LandfillPreparationDraft draft, bool hasSubsections)
        {
            if (!hasSubsections) return MixedShoulderEdge(draft);
            int edge = -1;
            for (int i = 0; i < draft.Choices.Length; i += 3)
            {
                if (draft.Choices[i] == 0) continue;
                if (edge >= 0 || (draft.Choices[i] != 2 && draft.Choices[i] != 4) ||
                    DraftRatio(draft.Choices[i + 1]) < 2) return -1;
                edge = i / 3;
            }
            return edge;
        }

        // Independent shoulders meet the stock boundary before reaching either corner.
        // A connected outward pair reaches its shared node and uses the corner path.
        internal static int IndependentShoulderCount(LandfillPreparationDraft draft)
        {
            int count = 0;
            for (int i = 0; i < draft.Choices.Length; i += 3)
            {
                int treatment = draft.Choices[i];
                if (treatment == 0) continue;
                if (DraftRatio(draft.Choices[i + 1]) < 2) return 0;
                if (treatment == 3) continue;
                if (treatment != 2 && treatment != 4) return 0;
                if (draft.Choices[i + 2] / 6 % DraftSectionBase == 0 &&
                    draft.Choices[(i + draft.Choices.Length - 3) % draft.Choices.Length] != 0) return 0;
                count++;
            }
            return count > 1 ? count : 0;
        }

        internal static bool UsesExteriorSubsections(LandfillPreparationDraft draft)
        {
            bool active = false;
            for (int i = 0; i < draft.Choices.Length; i += 3)
            {
                int treatment = draft.Choices[i];
                if (treatment == 0) continue;
                if ((treatment != 2 && treatment != 4) || DraftRatio(draft.Choices[i + 1]) < 2) return false;
                active = true;
            }
            return active;
        }

        private static IEnumerable<int> ExteriorSubsectionEdges(LandfillPreparationDraft draft)
        {
            for (int i = 0; i < draft.Choices.Length; i += 3)
                if (draft.Choices[i] != 0) yield return i / 3;
        }

        private string ValidateExteriorSubsections(Entity site, LandfillPreparationDraft draft)
        {
            if (PlayerOutwardCellCount(site) == 0 || !EntityManager.HasBuffer<LandfillCornerFinish>(site))
                return "Recalculate the shoulder subsections against the current survey.";
            var expected = ExteriorSubsectionEdges(draft).ToDictionary(edge => edge, _ => 1);
            foreach (var section in EntityManager.GetBuffer<LandfillGradingSubsection>(site, true))
            {
                if (!expected.TryGetValue(section.Edge, out int count)) return "A saved subsection has no matching edge.";
                expected[section.Edge] = count + 1;
            }
            var quotedEdges = new HashSet<int>(expected.Keys.Where(edge => draft.Choices[edge * 3] == 2));
            // A positive smoothing allowance is optional, once per Hybrid edge.
            var optionalHybrid = new HashSet<int>(expected.Keys.Where(edge => draft.Choices[edge * 3] == 4));
            foreach (var piece in EntityManager.GetBuffer<LandfillCornerFinish>(site, true))
            {
                if (!expected.TryGetValue(piece.Node, out int count) || count == 0 ||
                    piece.Dirt != (draft.Choices[piece.Node * 3] == 2) || piece.Surface.Length < 3 || piece.Fence.Length < 2)
                    return "A saved subsection has no matching shoulder surface or fence.";
                expected[piece.Node] = count - 1;
            }
            if (expected.Values.Any(count => count != 0)) return "The saved grade is missing a shoulder surface.";
            if (EntityManager.HasBuffer<LandfillGradingTopsoil>(site))
                foreach (var quote in EntityManager.GetBuffer<LandfillGradingTopsoil>(site, true))
                    if (!(quotedEdges.Remove(quote.Location - 1) || optionalHybrid.Remove(quote.Location - 1)) || !math.isfinite(quote.Volume) ||
                        quote.Volume <= 0 || quote.Volume > 1e9)
                        return "The imported soil does not match the outward subsections.";
            return quotedEdges.Count == 0 ? "" : "The saved plan is missing an outward subsection soil quote.";
        }

        internal bool HasIndependentShoulders(Entity site) =>
            EntityManager.HasComponent<LandfillPreparationDraft>(site) &&
            IndependentShoulderCount(EntityManager.GetComponentData<LandfillPreparationDraft>(site)) > 0;

        internal sealed class ShoulderReview
        {
            internal readonly Dictionary<int2,LandfillOutwardGradeCell> Cells = new Dictionary<int2,LandfillOutwardGradeCell>();
            internal readonly List<LandfillCornerFinish> Surfaces = new List<LandfillCornerFinish>();
            internal readonly List<LandfillGradingTopsoil> Quotes = new List<LandfillGradingTopsoil>();
            internal readonly HashSet<int> Starts = new HashSet<int>(), Ends = new HashSet<int>();
            internal int NextEdge, NextJoin, NextIsolated;
            internal readonly Dictionary<int,long> SpreadCuts = new Dictionary<int,long>();
            internal readonly Dictionary<int3,int> PendingMoundCuts = new Dictionary<int3,int>();
            internal float RetryReturn;
            internal int RetryFanTrial;
            internal readonly Dictionary<int,LandfillOutwardGradeCell[]> StraightBanks = new Dictionary<int,LandfillOutwardGradeCell[]>();
            internal CornerShoreline Shore;
            internal bool InwardDone;
            internal float2[] Outline;
            internal object Survey;
        }

        // A lone outward bank still needs both end transitions. Keep the existing
        // saved format and exclude hybrid, inward and multi-section packets.
        internal static bool IsSingleDirtShoulder(LandfillPreparationDraft draft)
        {
            int edge = MixedShoulderEdge(draft);
            return edge >= 0 && draft.Choices[edge * 3] == 2 && UsesExteriorSubsections(draft);
        }

        internal string PrepareIndependentShoulders(ShoulderReview stage, Entity site, LandfillPreparationDraft draft,
            FixedList4096Bytes<LandfillGradingMound> mounds, string packet, out LandfillOutwardGradeCell[] plan,
            out List<LandfillCornerFinish> finish, out List<LandfillGradingTopsoil> soil)
        {
            plan = null;
            finish = null;
            soil = null;
            bool single = IsSingleDirtShoulder(draft);
            string header = single ? "mixed-shoulder\n" : "independent-shoulders\n";
            if ((!single && IndependentShoulderCount(draft) == 0) || packet.Length > (single ? 360000 : 480000) || !packet.StartsWith(header, StringComparison.Ordinal))
                return "Leave the original corner ends clear for each independent shoulder.";

            var outline = ReadGradingFootprint(EntityManager.GetBuffer<LandfillPreparationOutline>(site, true));
            if (stage.Outline == null) { stage.Outline = outline; stage.Survey = m_OutwardSurveyFeatures; }
            else if (!stage.Outline.SequenceEqual(outline) || !ReferenceEquals(stage.Survey, m_OutwardSurveyFeatures))
                return "The survey changed during grading review. Retry the plan.";
            var rowsByEdge = new List<string>[outline.Length];
            foreach (string row in packet.Substring(header.Length).Split('\n'))
            {
                string[] fields = row.Split(',');
                if (fields.Length != 5 || !int.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out int edge) ||
                    edge >= outline.Length || draft.Choices[edge * 3] == 0)
                    return "A measured grading cell does not belong to an active edge.";
                (rowsByEdge[edge] ??= new List<string>()).Add(row);
            }
            var all = stage.Cells;
            var surfaces = stage.Surfaces;
            var quotes = stage.Quotes;
            var inwardDraft = draft;
            var inwardRows = new List<string>();
            for (int edge = 0; edge < outline.Length; edge++)
            {
                int i = edge * 3;
                int treatment = draft.Choices[i];
                if (treatment == 0) continue;
                if (rowsByEdge[edge] == null) return $"Edge {edge + 1} has no measured grade to build.";
                if (treatment == 3)
                {
                    inwardRows.AddRange(rowsByEdge[edge]);
                    continue;
                }
                inwardDraft.Choices[i] = 0;
                if (edge < stage.NextEdge) continue;
                float length = math.distance(outline[edge], outline[(edge + 1) % outline.Length]);
                ReadGradingEdgeRange(draft.Choices[i + 2], length, out float start, out float end);
                Mod.log.Info($"STRAIGHT_FIT edge={edge+1} from={start:F2} to={end:F2} length={length:F2} measuredCells={rowsByEdge[edge].Count}");
                // Adjacent exterior shoulders can share a node. Validate their actual
                // geometry below instead of requiring a return on both sides.
                if ((start <= 0 && draft.Choices[(i + draft.Choices.Length - 3) % draft.Choices.Length] == 3) ||
                    (end >= length && draft.Choices[(i + 3) % draft.Choices.Length] == 3))
                    return $"Leave room for a fence return where Edge {edge + 1} meets another graded side.";
                var onlyShoulder = draft;
                for (int choice = 0; choice < onlyShoulder.Choices.Length; choice += 3)
                    if (choice != i) onlyShoulder.Choices[choice] = 0;
                string error = PrepareSignedGrade(site, onlyShoulder, mounds,
                    "mixed-shoulder\n" + string.Join("\n", rowsByEdge[edge]), out var cells, out var exterior, out var quote, edge, draft, stage.PendingMoundCuts, stage.SpreadCuts);
                if (error.Length != 0) return $"Edge {edge + 1}. {error}";
                // Report the complete conflicting interval, including the native footing.
                // Keep the longer clear side and rebuild it from scratch in the editor.
                var hits=cells.Where(c=>all.ContainsKey(c.Pixel)).ToArray();
                if(hits.Length>0){
                    var grid=World.GetExistingSystemManaged<TerrainSystem>().GetHeightData(waitForPending:true);
                    if(!grid.isCreated)return "Terrain unavailable. Retry grading after the terrain finishes loading.";
                    var origin=outline[edge];
                    var axis=math.normalizesafe(outline[(edge+1)%outline.Length]-origin);
                    float low=length,high=0;
                    foreach(var hit in hits){
                        float along=math.clamp(math.dot((float2)hit.Pixel/grid.scale.xz-grid.offset.xz-origin,axis),start,end);
                        low=math.min(low,along);high=math.max(high,along);
                    }
                    bool trimStart=end-high>=low-start;
                    float step=length/math.ceil(length/8f);
                    int steps=1+(int)math.floor((trimStart?high-start:end-low)/step);
                    int owner=all[hits[0].Pixel].Operation;
                    string side=trimStart?"start":"end";
                    Mod.log.Info($"SHOULDER_OVERLAP edge={edge+1} owner={owner} hits={hits.Length} low={low:F2} high={high:F2} trim={side} steps={steps}");
                    return $"Edge {edge+1} overlaps another grading section on the native terrain grid. Shorten the {side} by {steps} survey intervals (about {steps*step:F1} m).";
                }
                if (!Add(cells)) return $"Edge {edge+1} contains duplicate terrain samples.";
                if (exterior[0].Dirt && (FixedGradeNeighbor(draft,edge,true) || FixedGradeNeighbor(draft,edge,false)))
                    stage.StraightBanks[edge] = cells.ToArray();
                surfaces.Add(exterior[0]);
                if (quote != null) quotes.AddRange(quote);
                stage.NextEdge = edge + 1;
                return null; // Resume on the next UI update, before publishing any buffers.
            }
            if (!stage.InwardDone && inwardRows.Count > 0)
            {
                string error = PrepareSignedGrade(site, inwardDraft, mounds, "interior\n" + string.Join("\n", inwardRows),
                    out var cells, out _, out _, completeDraft: draft, sharedCuts: stage.PendingMoundCuts, spread: stage.SpreadCuts);
                if (error.Length != 0) return error;
                if (!Add(cells)) return "An inward edge or waste destination overlaps a shoulder on the native terrain grid.";
                stage.InwardDone = true;
                return null;
            }
            var area = EntityManager.GetComponentData<LandfillPreparationProject>(site).Area;
            if (stage.PendingMoundCuts.Count != 0) return "A shared mound still has unplaced waste. Review the receiving edges.";
            // Settle shared terrain and net material quotes before fixed ends.
            if (!single && stage.NextJoin < surfaces.Count)
            {
                JoinClearOutwardEnds(area, outline, all, surfaces, quotes, stage);
                return null;
            }
            if (stage.NextIsolated < surfaces.Count*2)
            {
                int pass=stage.NextIsolated++;
                FitFixedNeighborFan(area,stage,draft,pass/2,(pass&1)!=0);
                return null;
            }
            var combined = all.Values.OrderBy(cell => cell.Pixel.y).ThenBy(cell => cell.Pixel.x).ToArray();
            if (combined.Length == 0) return "The selected edges have no measured grading changes.";
            
            try
            {
                _ = LandfillOutwardFenceRoute.ReadSubsections(EntityManager, area, outline, surfaces);
            }
            catch (InvalidOperationException error) { return error.Message; }
            var gradeGrid = World.GetExistingSystemManaged<TerrainSystem>().GetHeightData(waitForPending:true);
            if (!gradeGrid.isCreated) return "Terrain unavailable. Retry grading after the terrain finishes loading.";
            LandfillBankFairing.Apply(combined, outline, surfaces, gradeGrid.scale, gradeGrid.offset);
            if (surfaces.All(piece => piece.Dirt))
                EaseFixedReturns(combined, surfaces, draft, gradeGrid.scale, gradeGrid.offset, quotes);
            bool mixedBanks=surfaces.Any(s=>s.Dirt) && surfaces.Any(s=>!s.Dirt);
            if (mixedBanks || (surfaces.Count>0 && surfaces.All(piece=>piece.Dirt) && combined.All(c=>c.Units>0)))
            {
                long before=combined.Sum(c=>(long)c.Units);
                double billedBefore=quotes.Sum(q=>q.Volume);
                string issue=RepairJoinedBanks(ref combined,outline,surfaces,gradeGrid,quotes,draft);
                if(issue.Length!=0) return issue;
                if(mixedBanks){
                    issue=SmoothHybridInterior(ref combined,outline,surfaces,gradeGrid,quotes,mounds,draft);
                    if(issue.Length!=0)return issue;
                    double density=(double)gradeGrid.scale.x*gradeGrid.scale.y*gradeGrid.scale.z;
                    if(Math.Abs(combined.Sum(c=>(long)c.Units)-before-(quotes.Sum(q=>q.Volume)-billedBefore)*density)>.5)
                        return "The mixed bank repair did not balance its added soil. Review the plan.";
                }
            }
            // Finish a shared Hybrid join only after both profiles and their
            // waste routes are settled. Keep each operation's volume intact.
            if(combined.Any(c=>c.Units<0)){
                var joins=Enumerable.Range(0,outline.Length);
                foreach(int node in joins){
                    int left=(node+outline.Length-1)%outline.Length;
                    int a=draft.Choices[left*3],b=draft.Choices[node*3];
                    if(a<2||b<2||(a==2&&b==2))continue;
                    float guard=math.length(1f/gradeGrid.scale.xz);
                    bool Eligible(LandfillOutwardGradeCell cell){
                        int op=cell.Operation;
                        if(op!=-(node+1)&&op!=left+1&&op!=node+1)return false;
                        float2 p=(float2)cell.Pixel/gradeGrid.scale.xz-gradeGrid.offset.xz;
                        if(math.distance(p,outline[node])>42f)return false;
                        foreach(var n in outline)if(math.distance(p,n)<=guard)return false;
                        foreach(var mound in mounds)if(math.distance(p,mound.Center)<=mound.Radius+guard)return false;
                        foreach(var face in surfaces)
                        for(int j=1;j<face.Fence.Length;j++){
                            var a=face.Fence[j-1];var v=face.Fence[j]-a;
                            if(math.distance(p,a+v*math.saturate(math.dot(p-a,v)/math.max(.001f,math.lengthsq(v))))<=guard)return false;
                        }
                        return true;
                    }
                    Mod.log.Info($"MIXED_JOIN corner={node+1} left={left+1} right={node+1}");
                    LandfillBankFairing.Apply(combined,outline,surfaces,gradeGrid.scale,gradeGrid.offset,Eligible);
                }
            }
            SmoothCutEnds(combined,outline,draft,mounds,surfaces,gradeGrid.scale,gradeGrid.offset);
            string spreadError=FitUniformLayer(ref combined,gradeGrid,outline,mounds,stage.SpreadCuts);
            if(spreadError.Length!=0)return spreadError;
            if(mixedBanks){
                string bankIssue=CheckProposedBank(combined,outline,surfaces,gradeGrid);
                if(bankIssue.Length!=0)return bankIssue;
            }
            // Check pure dirt plans against the final unique terrain samples.
            // Mixed plans can reuse waste and must retain their separate budget.
            if (UsesExteriorSubsections(draft) && surfaces.All(piece => piece.Dirt))
            {
                double scale = (double)gradeGrid.scale.x * gradeGrid.scale.y * gradeGrid.scale.z;
                long units = combined.Sum(cell => (long)cell.Units);
                double billed = quotes.Sum(line => line.Volume);
                Mod.log.Info($"DIRT_BALANCE cells={combined.Length} uniqueM3={units/scale:F3} quotedM3={billed:F3}");
                if (Math.Abs(billed * scale - units) > 0.5)
                    return "The soil estimate differs from the final terrain. Review the edge transitions and retry.";
            }
            plan = combined;
            finish = surfaces;
            soil = quotes.Count > 0 ? quotes : null;
            return "";

            bool Add(LandfillOutwardGradeCell[] cells)
            {
                foreach (var cell in cells)
                    if (!all.TryAdd(cell.Pixel, cell)) return false;
                return true;
            }
        }

        // A mixed draft stores one cover per shoulder. Extend the facing ends
        // to a common seam, leaving the two original access-side anchors intact.
        private void JoinClearOutwardEnds(Entity area, float2[] outline,
            Dictionary<int2,LandfillOutwardGradeCell> all, List<LandfillCornerFinish> surfaces,
            List<LandfillGradingTopsoil> quotes, ShoulderReview stage)
        {
            var system = World.GetExistingSystemManaged<TerrainSystem>();
            var terrain = system.GetHeightData(waitForPending:true);
            var starts = stage.Starts;
            var ends = stage.Ends;
            int stop = ++stage.NextJoin;
            for (int i = stop - 1; i < stop; i++)
            {
                var a = surfaces[i];
                int node = (a.Node + 1) % outline.Length;
                int j = surfaces.FindIndex(p => p.Node == node);
                if (j < 0 || j == i || ends.Contains(i) || starts.Contains(j)) continue;
                var b = surfaces[j];
                float2 origin = outline[node];
                int n = a.Fence.Length;
                float2 left = a.Fence[n-1], right = b.Fence[0];
                float2 toeA = a.Fence[n-2], toeB = b.Fence[1];
                float2 va = toeA-left, vb = toeB-right;
                float2 na = math.normalizesafe(va), nb = math.normalizesafe(vb);
                bool fan = math.dot(na,nb) < .5f;
                if (math.distance(left,right) < 1f || math.min(math.length(va),math.length(vb))<1f ||
                    a.Fence.Length+7>a.Surface.Capacity || b.Fence.Length+7>b.Surface.Capacity) continue;
                if (fan)
                {
                    // Only convex dirt returns. Never bridge an inward cut or an access opening.
                    if (!a.Dirt || !b.Dirt || math.dot(na,nb)<-.985f ||
                        math.dot(origin-left,nb)<=0 || math.dot(origin-right,na)<=0) continue;
                }
                else if (math.dot(nb,right-left) < -.1f) continue;
                // Search from full reach down, regardless of the corner angle.
                // Keep the accepted shoulders fixed and move only their shared return.
                var waterSystem = World.GetExistingSystemManaged<WaterSystem>();
                if (stage.Shore == null || stage.Shore.Index != i)
                    stage.Shore = new CornerShoreline { Index = i };
                var shore = stage.Shore;
                int steps = math.max(1, (int)math.ceil(math.max(math.length(va),math.length(vb)) * 2f));
                var clock = System.Diagnostics.Stopwatch.StartNew();
                while (shore.Attempt < steps)
                {
                if (clock.Elapsed.TotalMilliseconds >= 6)
                {
                    stage.NextJoin--;
                    return;
                }
                int attempt = shore.Attempt++;
                float share = 1f - (float)attempt / steps;
                if (share * math.min(math.length(va),math.length(vb)) < 1f) break;
                try
                {
                    a=surfaces[i]; b=surfaces[j];
                    var outside = math.normalize(na+nb);
                    var seam = origin - (a.Dirt && b.Dirt ? LandfillOutwardCornerGrade.DirtLap : 2f)*outside;
                    var path = new List<float2>();
                    // Interpolate in world space. Rotating an interpolated radius
                    // around a moving anchor forms a spike for unequal shoulder runs.
                    // Measure each depth from its own shoulder, including unequal slopes.
                    float radius=share*math.min(72f,.42f*math.min(math.length(va),math.length(vb)));
                    if(fan)
                    {
                        toeA=left+va*share;
                        toeB=right+vb*share;
                    }
                    float2 control=origin+outside*(2*radius)-.5f*(toeA+toeB-2*origin);
                    for (int k=0;k<=12;k++)
                    {
                        float t = k/12f;
                        if (fan)
                        {
                            path.Add(math.lerp(math.lerp(toeA,control,t),math.lerp(control,toeB,t),t));
                            continue;
                        }
                        float2 anchor = t <= .5f ? math.lerp(left,origin,2*t) : math.lerp(origin,right,2*t-1);
                        float f = math.smoothstep(0f,1f,t);
                        path.Add(anchor + math.normalizesafe(math.lerp(na,nb,t))*(share*math.lerp(math.length(va),math.length(vb),f)));
                    }
                    var ring = new List<float2>(path) {right,origin,left};
                    if (fan && path.Any(p=>LandfillOutwardCornerGrade.InsideRing(outline,p))) continue;
                    float2 low = origin, high = origin;
                    foreach (var p in ring) { low = math.min(low,p); high = math.max(high,p); }
                    const float blend = 24f;
                    var sideA = Enumerable.Range(0,a.Surface.Length).Select(k=>a.Surface[k]).ToArray();
                    var sideB = Enumerable.Range(0,b.Surface.Length).Select(k=>b.Surface[k]).ToArray();
                    int2 lo = (int2)math.floor((low-blend+terrain.offset.xz)*terrain.scale.xz);
                    int2 hi = (int2)math.ceil((high+blend+terrain.offset.xz)*terrain.scale.xz);
                    if (math.any(lo < 1) || math.any(hi >= terrain.resolution.xz-1) ||
                        (long)(hi.x-lo.x+1)*(hi.y-lo.y+1)>(fan?12000:8000)) continue;
                    float shoreDistance = shore.Clearance(waterSystem, ring);
                    if (shoreDistance < 0f) { Mod.log.Info($"JOIN_WATER node={node+1} unavailable"); break; }
                    if (shoreDistance < CornerShoreline.Target) continue;
                    float Ground(float2 p) => TerrainUtils.SampleHeight(ref terrain,new float3(p.x,0,p.y));
                    // Use the measured full sections back from the tapered ends.
                    float Top(float2 p,float2 normal,int edge)
                    {
                        float best = Ground(p);
                        foreach (var c in all.Values)
                        {
                            if (c.Operation != edge+1 || c.Units <= 0) continue;
                            var v = (float2)c.Pixel/terrain.scale.xz-terrain.offset.xz-p;
                            if (math.length(v)>42f || math.dot(v,normal)<-4f) continue;
                            best = math.max(best,c.Height+c.Units/terrain.scale.y);
                        }
                        return best;
                    }
                    float topA=Top(left,na,a.Node), topB=Top(right,nb,node);
                    var added = new Dictionary<int2,LandfillOutwardGradeCell>();
                    int bankCells=0;
                    for (int y=lo.y;y<=hi.y;y++)
                    for (int x=lo.x;x<=hi.x;x++)
                    {
                        int2 pixel = new int2(x,y);
                        float2 p = (float2)pixel/terrain.scale.xz-terrain.offset.xz;
                        // Continue the two outward shoulders back across the original
                        // bank. Never fill across an approved hybrid cut or waste move.
                        bool bank=LandfillOutwardCornerGrade.InsideRing(outline,p);
                        float2 probe=p;
                        float bankWeight=1f;
                        if (bank)
                        {
                            if (!a.Dirt && !b.Dirt) continue;
                            float2 closest=origin;
                            for (int k=0;k<outline.Length;k++)
                            {
                                float2 start=outline[k], v=outline[(k+1)%outline.Length]-start;
                                float2 foot=start+v*math.saturate(math.dot(p-start,v)/math.max(.001f,math.lengthsq(v)));
                                if (math.distancesq(p,foot)<math.distancesq(p,closest)) closest=foot;
                            }
                            float inset=math.distance(p,closest);
                            if (inset>=24f) continue;
                            probe=closest+outside*1f;
                            bankWeight=1f-math.smoothstep(10f,24f,inset);
                        }
                        bool gap = LandfillOutwardCornerGrade.InsideRing(ring,probe);
                        if (all.TryGetValue(pixel,out var original) &&
                            (original.Units < 0 || original.Operation != a.Node+1 && original.Operation != node+1)) continue;
                        // A Hybrid face owns its waste placements and cuts. Join to
                        // their finished levels without reassigning them to dirt.
                        if (a.Dirt!=b.Dirt && original.Operation==(!a.Dirt?a.Node:node)+1) continue;
                        float da = math.abs(CrossGradeVectors(p-left,na)), db = math.abs(CrossGradeVectors(p-right,nb));
                        bool onA = !gap && da < blend && LandfillOutwardCornerGrade.InsideRing(sideA,probe);
                        bool onB = !gap && db < blend && LandfillOutwardCornerGrade.InsideRing(sideB,probe);
                        if (!gap && !onA && !onB) continue;
                        float t = da/math.max(.001f,da+db);
                        if (!gap) t = onA ? 0f : 1f;
                        float2 anchor = t <= .5f ? math.lerp(left,origin,2*t) : math.lerp(origin,right,2*t-1);
                        float f = math.smoothstep(0f,1f,t);
                        float2 normal = math.normalizesafe(math.lerp(na,nb,t));
                        float depth = share * math.lerp(math.length(va),math.length(vb),f);
                        float u = math.saturate(math.dot(p-anchor,normal)/depth);
                        float before=Ground(p);
                        float target=math.lerp(math.lerp(topA,topB,f),Ground(anchor+normal*depth),u);
                        if (fan && gap)
                        {
                            // Use the actual two sides of the pointed lot and the sampled
                            // replacement perimeter. Tie both ends to the neighboring banks.
                            float d0=math.distance(probe,left+(origin-left)*math.saturate(
                                math.dot(probe-left,origin-left)/math.max(.001f,math.lengthsq(origin-left))));
                            float d1=math.distance(probe,right+(origin-right)*math.saturate(
                                math.dot(probe-right,origin-right)/math.max(.001f,math.lengthsq(origin-right))));
                            float dst=float.MaxValue;
                            float2 foot=path[0];
                            for (int k=1;k<path.Count;k++)
                            {
                                float2 v=path[k]-path[k-1];
                                float2 q=path[k-1]+v*math.saturate(math.dot(probe-path[k-1],v)/math.max(.001f,math.lengthsq(v)));
                                float sq=math.distancesq(q,probe);
                                if(sq<dst){dst=sq;foot=q;}
                            }
                            float run=math.sqrt(dst);
                            float slope=math.min(d0,d1)/math.max(.01f,math.min(d0,d1)+run);
                            target=math.lerp(math.lerp(topA,topB,f),Ground(foot),slope);
                        }
                        // Blend back into the already graded shoulders. Tapering
                        // to original ground at both seams dug two long trenches.
                        float feather=gap ? 1f : 1f-math.smoothstep(0f,blend,onA?da:db);
                        int units=original.Units+(int)math.round(((target-before)*terrain.scale.y-original.Units)*feather*bankWeight);
                        if (units<=original.Units) continue;
                        if (bank) bankCells++;
                        if (units>0) added[pixel]=new LandfillOutwardGradeCell {
                            Pixel=pixel, Height=before, Units=units, Operation=-(node+1) };
                    }
                    // Close local troughs across the two bank tapers after composing
                    // both grades. Only bridge between higher opposing samples.
                    // Use the same reviewed, quoted and undoable cells as the join.
                    if (a.Dirt && b.Dirt && added.Count > 0)
                    {
                        var candidates = new HashSet<int2>(added.Keys);
                        foreach (var key in added.Keys)
                        for (int dz=-2;dz<=2;dz++)
                        for (int dx=-2;dx<=2;dx++)
                        {
                            var k=key+new int2(dx,dz);
                            if (math.any(k<lo) || math.any(k>hi)) continue;
                            var pos=(float2)k/terrain.scale.xz-terrain.offset.xz;
                            if (LandfillOutwardCornerGrade.InsideRing(outline,pos) ||
                                LandfillOutwardCornerGrade.InsideRing(ring,pos) ||
                                LandfillOutwardCornerGrade.InsideRing(sideA,pos) ||
                                LandfillOutwardCornerGrade.InsideRing(sideB,pos)) candidates.Add(k);
                        }
                        float Level(int2 k)
                        {
                            if (math.any(k<lo) || math.any(k>hi)) return float.NegativeInfinity;
                            if (added.TryGetValue(k,out var cell) || all.TryGetValue(k,out cell))
                                return cell.Height+cell.Units/terrain.scale.y;
                            return Ground((float2)k/terrain.scale.xz-terrain.offset.xz);
                        }
                        var axes=new[]{new int2(1,0),new int2(0,1),new int2(1,1),new int2(1,-1)};
                        var repairs=new List<LandfillOutwardGradeCell>();
                        foreach(var k in candidates)
                        {
                            if(all.TryGetValue(k,out var oldCell) && (oldCell.Units<0 ||
                                oldCell.Operation!=a.Node+1 && oldCell.Operation!=node+1)) continue;
                            float baseLevel=Level(k), bridge=baseLevel;
                            foreach(var axis in axes)
                            for(int r=1;r<=3;r++)
                            {
                                var step=axis*r;
                                if(math.length((float2)step/terrain.scale.xz)>12f) break;
                                bridge=math.max(bridge,math.min(Level(k-step),Level(k+step)));
                            }
                            if(bridge-baseLevel<.08f) continue;
                            float h=Ground((float2)k/terrain.scale.xz-terrain.offset.xz);
                            int delta=(int)math.round((bridge-h)*terrain.scale.y);
                            if(delta>oldCell.Units) repairs.Add(new LandfillOutwardGradeCell {
                                Pixel=k, Height=h, Units=delta, Operation=-(node+1) });
                        }
                        foreach(var repair in repairs) added[repair.Pixel]=repair;
                        // An end taper can leave a second, enclosed low behind the first
                        // repaired row. Only lift enclosed pockets in the checked bank.
                        for (int pass=0; pass<3; pass++)
                        {
                            var pockets=new List<LandfillOutwardGradeCell>();
                            foreach (var k in candidates)
                            {
                                if (all.TryGetValue(k,out var prior) && (prior.Units<0 ||
                                    prior.Operation!=a.Node+1 && prior.Operation!=node+1)) continue;
                                float h=Level(k), rim=float.PositiveInfinity;
                                foreach (var axis in axes)
                                    rim=math.min(rim,math.min(Level(k-axis*2),Level(k+axis*2)));
                                if (!math.isfinite(rim) || rim-h<.08f) continue;
                                var p=(float2)k/terrain.scale.xz-terrain.offset.xz;
                                float ground=Ground(p);
                                int lift=(int)math.round((rim-ground)*terrain.scale.y);
                                if (lift>0 && lift<2048) pockets.Add(new LandfillOutwardGradeCell {
                                    Pixel=k,Height=ground,Units=lift,Operation=-(node+1) });
                            }
                            if (pockets.Count==0) break;
                            foreach (var pocket in pockets) added[pocket.Pixel]=pocket;
                            Mod.log.Info($"JOIN_POCKETS node={node+1} pass={pass+1} lifted={pockets.Count}");
                        }
                        Mod.log.Info($"JOIN_TROUGH node={node+1} raised={repairs.Count}");
                    }
                    if (added.Count == 0) { Mod.log.Info($"MIXED_JOIN node={node+1} no fill"); continue; }
                    var raw=LandfillOutwardTerrainPatch.ReadCells(system,added.Keys);
                    var cells=added.Values.Select(c=> { c.RawBefore=raw[c.Pixel]; return c; }).ToArray();
                    long unitsTotal=cells.Sum(c=>(long)c.Units);
                    // All attempts start from the original pair. A rejected curve must
                    // never contribute a vertex or a quote to the smaller alternative.
                    if(n+8>a.Surface.Capacity || b.Fence.Length+8>b.Surface.Capacity) continue;
                    a.Fence.Length=n-1;
                    if(share<1) a.Fence.Add(path[0]);
                    for (int k=1;k<=6;k++) a.Fence.Add(path[k]);
                    var originalB=b.Fence;
                    b.Fence.Clear();
                    for(int k=6;k<12;k++) b.Fence.Add(path[k]);
                    if(share<1) b.Fence.Add(path[12]);
                    for(int k=1;k<originalB.Length;k++) b.Fence.Add(originalB[k]);
                    float2 begin=a.Surface[0], end=b.Surface[b.Surface.Length-1];
                    a.Surface.Clear(); a.Surface.Add(begin);
                    foreach(var p in a.Fence) a.Surface.Add(p);
                    a.Surface.Add(seam);
                    b.Surface.Clear(); b.Surface.Add(seam);
                    foreach(var p in b.Fence) b.Surface.Add(p);
                    b.Surface.Add(end);
                    var trial=new List<LandfillCornerFinish>(surfaces);
                    trial[i]=a; trial[j]=b;
                    string issue=ReviewOutwardGround(cells,a,ref terrain,m_OutwardSurveyFeatures,out _,unitsTotal,true);
                    if (issue.Length==0) issue=ReviewOutwardGround(cells,b,ref terrain,m_OutwardSurveyFeatures,out _,unitsTotal,true);
                    if (issue.Length!=0) throw new InvalidOperationException(issue);
                    _=LandfillOutwardFenceRoute.ReadSubsections(EntityManager,area,outline,trial);
                    long priorUnits=cells.Sum(c=>all.TryGetValue(c.Pixel,out var old)?(long)old.Units:0L);
                    double volume=(unitsTotal-priorUnits)/((double)terrain.scale.x*terrain.scale.y*terrain.scale.z);
                    quotes.Add(new LandfillGradingTopsoil { Location=-(node+1), Volume=volume });
                    Mod.log.Info($"JOIN_WATER node={node+1} wetSampleMetres={shoreDistance:F2} searchRadius=12 target={CornerShoreline.Target:F2} candidates={attempt+1} stepMaxM=0.5");
                    Mod.log.Info($"JOIN_BANK node={node+1} raised={bankCells} dirt={a.Dirt}/{b.Dirt}");
                    surfaces[i]=a; surfaces[j]=b;
                    foreach(var c in cells) all[c.Pixel]=c;
                    ends.Add(i); starts.Add(j);
                    Mod.log.Info($"MIXED_JOIN node={node+1} cells={cells.Length} soilM3={volume:F2} reach={math.length(va)*share:F2}/{math.length(vb)*share:F2} fan={fan} fraction={share:F2}");
                    break;
                }
                catch (InvalidOperationException ex)
                {
                    Mod.log.Info($"JOIN_REJECT node={node+1} fraction={share:F3} reason={ex.Message}");
                    if (!ex.Message.Contains("Water") && !ex.Message.Contains("water"))
                        shore.Attempt += math.max(1, steps / 20);
                }
                }
                if (!ends.Contains(i)) Mod.log.Info($"MIXED_JOIN node={node+1} kept separate after {shore.Attempt} clearance checks");
                stage.Shore = null;
            }
        }

        internal string PrepareSignedSubsections(Entity site, LandfillPreparationDraft draft,
            FixedList4096Bytes<LandfillGradingMound> primary, List<LandfillGradingSubsection> extra, string packet,
            out LandfillOutwardGradeCell[] plan, out List<LandfillCornerFinish> finish, out List<LandfillGradingTopsoil> soil)
        {
            plan = null;
            finish = null;
            soil = null;
            int[] active = ExteriorSubsectionEdges(draft).ToArray();
            string[] pieces = packet.Substring("shoulder-subsections\n".Length).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (!UsesExteriorSubsections(draft) || extra == null || extra.Count == 0 || pieces.Length != active.Length + extra.Count)
                return "The measured cells do not match the saved shoulder subsections.";
            var all = new Dictionary<int2, LandfillOutwardGradeCell>();
            var surfaces = new List<LandfillCornerFinish>();
            var volumes = new SortedDictionary<int, double>();
            for (int i = 0; i < pieces.Length; i++)
            {
                var current = draft;
                bool additional = i >= active.Length;
                var section = additional ? extra[i - active.Length] : default;
                int edge = additional ? section.Edge : active[i];
                for (int index = 0; index < current.Choices.Length; index += 3)
                    if (index / 3 != edge) current.Choices[index] = 0;
                var mounds = primary;
                if (additional)
                {
                    current.Choices[edge * 3 + 1] = section.Width;
                    current.Choices[edge * 3 + 2] = section.Range;
                    mounds.Clear();
                    foreach (var point in section.Mounds) mounds.Add(new LandfillGradingMound { Edge = edge, Millimetres = point });
                }
                string result = PrepareSignedGrade(site, current, mounds,
                    "mixed-shoulder\n" + pieces[i].Replace(';', '\n'),
                    out var cells, out var exterior, out var topsoil, edge, draft);
                if (result.Length != 0) return $"Edge {edge + 1}, shoulder section {i + 1}. {result}";
                foreach (var cell in cells)
                    if (!all.TryAdd(cell.Pixel, cell)) return "Two subsections share a terrain sample or waste destination.";
                surfaces.Add(exterior[0]);
                if (topsoil != null)
                {
                    volumes.TryGetValue(edge + 1, out double before);
                    volumes[edge + 1] = before + topsoil[0].Volume;
                }
            }
            var outline = ReadGradingFootprint(EntityManager.GetBuffer<LandfillPreparationOutline>(site, true));
            var area = EntityManager.GetComponentData<LandfillPreparationProject>(site).Area;
            plan = all.Values.ToArray();
            try
            {
                _ = LandfillOutwardFenceRoute.ReadSubsections(EntityManager, area, outline, surfaces);
            }
            catch (InvalidOperationException error) { return error.Message; }
            finish = surfaces;
            if (volumes.Count > 0)
                soil = volumes.Select(entry => new LandfillGradingTopsoil { Location = entry.Key, Volume = entry.Value }).ToList();
            return "";
        }

        private static void SmoothCutEnds(LandfillOutwardGradeCell[] combined,float2[] outline,LandfillPreparationDraft draft,
            FixedList4096Bytes<LandfillGradingMound> mounds,List<LandfillCornerFinish> surfaces,float3 scale,float3 offset)
        {
            if (combined.Any(c=>c.Units<0))
            {
                var bank=combined.ToDictionary(c=>c.Pixel);
                var guard=math.length(1f/scale.xz);
                bool Movable(LandfillOutwardGradeCell c)
                {
                    // Blend across both participating inside cuts, including short returns.
                    int edge=c.Operation-1;
                    if(c.Units>=-1 || edge<0 || edge>=outline.Length || draft.Choices.Length!=3*outline.Length ||
                       (draft.Choices[3*edge]!=4 && draft.Choices[3*edge]!=3)) return false;
                    var pos=(float2)c.Pixel/scale.xz-offset.xz;
                    if(math.min(math.distance(pos,outline[edge]),math.distance(pos,outline[(edge+1)%outline.Length]))>44 ||
                       !LandfillOutwardCornerGrade.InsideRing(outline,pos))return false;
                    var p=(float2)c.Pixel/scale.xz-offset.xz;
                    foreach(var m in mounds)if(math.distance(p,m.Center)<=m.Radius+guard)return false;
                    foreach(var face in surfaces)
                    for(int j=1;j<face.Fence.Length;j++){
                        var a=face.Fence[j-1];var d=face.Fence[j]-a;
                        if(math.distance(p,a+d*math.saturate(math.dot(p-a,d)/math.max(.001f,math.lengthsq(d))))<=guard)return false;
                    }
                    return CrossSteps.All(d=>bank.TryGetValue(c.Pixel+d,out var n)&&n.Units<0);
                }
                LandfillBankFairing.Apply(combined,outline,surfaces,scale,offset,Movable,2.25);
            }
        }

        internal string PrepareSignedGrade(Entity site, LandfillPreparationDraft draft,
            FixedList4096Bytes<LandfillGradingMound> mounds, string packet, out LandfillOutwardGradeCell[] plan,
            out List<LandfillCornerFinish> finish, out List<LandfillGradingTopsoil> soil, int subsectionEdge = -1,
            LandfillPreparationDraft? completeDraft = null, Dictionary<int3,int> sharedCuts = null, Dictionary<int,long> spread = null)
        {
            plan = null;
            finish = null;
            soil = null;
            int shoulder = subsectionEdge >= 0 ? subsectionEdge : MixedShoulderEdge(draft);
            bool dirt = shoulder >= 0 && draft.Choices[shoulder * 3] == 2;
            if (!(UsesInteriorGrade(draft) || shoulder >= 0) || !CurrentOutwardSurvey(site, draft) || m_PlatGradeTerrain.Length == 0)
                return "Conduct a current plat survey to build this grading plan.";
            string header = shoulder < 0 ? "interior\n" : "mixed-shoulder\n";
            if (packet.Length > (dirt ? 360000 : 120000) || !packet.StartsWith(header, StringComparison.Ordinal))
                return "The measured grading cells are missing or too large.";

            var system = World.GetExistingSystemManaged<TerrainSystem>();
            var terrain = system.GetHeightData(waitForPending: true);
            if (!terrain.isCreated || math.any(terrain.scale <= 0)) return "The native terrain is unavailable.";
            var outline = ReadGradingFootprint(EntityManager.GetBuffer<LandfillPreparationOutline>(site, true));
            var along = new float2[outline.Length];
            var lengths = new float[outline.Length];
            float winding = 0;
            for (int edge = 0; edge < outline.Length; edge++)
            {
                float2 a = outline[edge], b = outline[(edge + 1) % outline.Length];
                lengths[edge] = math.distance(a, b);
                along[edge] = math.normalizesafe(b - a);
                winding += CrossGradeVectors(a - outline[0], b - outline[0]);
            }
            if (math.abs(winding) < .1f) return "The surveyed landfill outline is invalid.";
            var gridClearance = .5f * math.length(1 / terrain.scale.xz);
            // Conservative local broad phase. Keep survey order and the exact polygon test.
            var nearbyTiles = new Dictionary<int2, List<PlatFeature>>();
            bool BlockedAt(float2 point)
            {
                int2 key = (int2)math.floor(point / 32f);
                if (!nearbyTiles.TryGetValue(key, out var nearby))
                {
                    nearby = new List<PlatFeature>();
                    float2 low = (float2)key * 32f;
                    foreach (var feature in m_OutwardSurveyFeatures)
                    {
                        float pad = gridClearance + math.max(4f, feature.TerrainBlendWidth) + .01f;
                        if (math.all(feature.Bounds.max >= low - pad) && math.all(feature.Bounds.min <= low + 32f + pad))
                            nearby.Add(feature);
                    }
                    nearbyTiles.Add(key, nearby);
                }
                return OutwardSurveyConflict(nearby, point, gridClearance) != null;
            }
            float run = GradingSurveyRun(ReadSurveyGradeProfiles(site));
            // Region 20 is one continuous inside bank. Reconstruct its real polyline
            // from the surveyed ring. Never authorize the area under a chord.
            bool Bend(int a,int b) => lengths[a] <= 16f && lengths[b] <= 16f &&
                math.dot(along[a],along[b]) >= .7660444f;
            bool CurveBand(int head, float2 p)
            {
                int n=outline.Length;
                if(n<3 || Bend((head+n-1)%n,head) || !Bend(head,(head+1)%n)) return false;
                int k=head;
                bool hit=false;
                do {
                    int next=(k+1)%n;
                    if(k!=head && draft.Choices[k*3]!=0) return false;
                    float2 d=p-outline[k];
                    float station=math.dot(d,along[k]);
                    float depth=CrossGradeVectors(along[k],d)*math.sign(winding);
                    if(station>=-.02f && station<=lengths[k]+.02f && depth>0 && depth<=run) hit=true;
                    int prev=(k+n-1)%n;
                    if(k!=head && station<=.02f && math.dot(d,along[prev])>=-.02f &&
                        depth>0 && math.lengthsq(d)<=run*run) hit=true;
                    if(!Bend(k,next)) break;
                    k=next;
                } while(k!=head);
                // Rounded inside returns only. Inside(pixel) protects supports and the lot.
                bool ReturnAt(int node,int neighbor)
                {
                    int type=draft.Choices[neighbor*3];
                    float radius=math.min(56f,lengths[neighbor]*.92f);
                    return type==0 && math.distancesq(p,outline[node])<=radius*radius;
                }
                return hit || ReturnAt(head,(head+n-1)%n) || ReturnAt((k+1)%n,(k+1)%n);
            }
            // A short, convex return can join two inward cuts inside the original rim.
            // Match the preview envelope. Inside(pixel) still protects the lot and perimeter.
            bool JoinedEnd(int middle, float2 p)
            {
                int n = outline.Length, a = (middle+n-1)%n, b = (middle+1)%n;
                float len = lengths[middle];
                if (n < 4 || len > 52 || draft.Choices[middle*3] != 0 ||
                    draft.Choices[a*3] != 3 || draft.Choices[b*3] != 3) return false;
                float sign = math.sign(winding);
                if (CrossGradeVectors(along[middle],along[a])*sign >= -.3f ||
                    CrossGradeVectors(along[middle],along[b])*sign <= .3f) return false;
                ReadGradingEdgeRange(draft.Choices[a*3+2],lengths[a],out _,out float stop);
                ReadGradingEdgeRange(draft.Choices[b*3+2],lengths[b],out float begin,out _);
                if (math.max(lengths[a]-stop,begin) > math.min(48f,len+5f)+.02f) return false;
                float depth = CrossGradeVectors(along[middle],p-outline[middle])*sign;
                float s = math.dot(along[middle],p-outline[middle]);
                float wing = math.min(32f,.7f*depth);
                return depth > 0 && depth <= math.min(run,80f)+.02f && s >= -wing-.02f && s <= len+wing+.02f &&
                    CrossGradeVectors(along[a],p-outline[a])*sign > 0 &&
                    CrossGradeVectors(along[b],p-outline[b])*sign > 0;
            }
            var supports = outline.Select(point => (int2)math.floor((point + terrain.offset.xz) * terrain.scale.xz)).ToArray();
            var rows = packet.Split('\n');
            if (rows.Length < 2 || rows.Length > (dirt ? 12001 : 4001)) return "The plan needs a bounded set of terrain cells.";
            var units = new Dictionary<int2, int>();
            var operation = new Dictionary<int2, int>();
            var crest = new HashSet<int2>();
            var exterior = new List<float2>();
            int importedUnits = 0;
            int shoulderWasteUnits = 0;
            var cornerCutByEdge = new int[outline.Length];
            var cutByEdge = new int[outline.Length];
            for (int i = 1; i < rows.Length; i++)
            {
                string[] fields = rows[i].Split(',');
                if (fields.Length != 5 || !Read(0, out int x) || !Read(1, out int z) ||
                    !Read(2, out int edge) || !Read(3, out int region) || !Read(4, out int delta) ||
                    edge < 0 || edge >= outline.Length || delta == 0 || Math.Abs((long)delta) >= 2048)
                    return "A measured grading cell is invalid.";
                bool shoulderFill = edge == shoulder && delta > 0 && (region == 1 || region == 3 || region == 13);
                int treatment = draft.Choices[edge * 3];
                bool curveCut = region == 20 && treatment == 3 && delta < 0;
                if (!shoulderFill && !curveCut && (delta > 0 || (region != 0 && region != 2) || (treatment != 3 && treatment != 4)))
                    return "A measured grading cell does not match its edge treatment.";
                var pixel = new int2(x, z);
                float2 point = Point(pixel);
                bool outsideFill = shoulderFill && region != 13;
                if (outsideFill ? !FreePixel(pixel) || LandfillOutwardCornerGrade.InsideRing(outline, point) : !Inside(pixel))
                    return "A grading cell touches protected perimeter ground or falls on the wrong side of the edge.";
                float2 offset = point - outline[edge];
                float station = math.dot(offset, along[edge]);
                float inset = CrossGradeVectors(along[edge], offset) * math.sign(winding);
                ReadGradingEdgeRange(draft.Choices[edge * 3 + 2], lengths[edge], out float start, out float end);
                float depth = outsideFill ? -inset : inset;
                // Only isolated corner cuts may recover the final two survey intervals.
                // Inside() above still enforces perimeter and node supports.
                if (treatment == 3 && region == 0 && delta < 0)
                {
                    int previous = (edge + outline.Length - 1) % outline.Length;
                    int next = (edge + 1) % outline.Length;
                    if (start <= 16f && draft.Choices[previous * 3] <= 1) start = 0;
                    if (lengths[edge] - end <= 16f && draft.Choices[next * 3] <= 1) end = lengths[edge];
                }
                bool inBand = station >= start - .02f && station <= end + .02f && depth > 0 && depth <= run;
                if(curveCut) inBand=CurveBand(edge,point);
                if (!inBand && treatment == 3 && region == 0 && delta < 0 && depth > 0 && depth <= run)
                    inBand = JoinedEnd((edge+1)%outline.Length,point) ||
                             JoinedEnd((edge+outline.Length-1)%outline.Length,point);
                if (!inBand || !units.TryAdd(pixel, delta))
                    return $"A cell falls outside the approved grade on Edge {edge + 1} or is duplicated.";
                operation.Add(pixel, edge + 1);
                if (shoulderFill)
                {
                    if (dirt) importedUnits += delta;
                    else shoulderWasteUnits += delta;
                    if (outsideFill) exterior.Add(point);
                    if (dirt && region == 13) crest.Add(pixel);
                }
                else
                {
                    cutByEdge[edge] -= delta;
                    if (region == 0) cornerCutByEdge[edge] -= delta;
                }

                bool Read(int field, out int value) => int.TryParse(fields[field], NumberStyles.AllowLeadingSign,
                    CultureInfo.InvariantCulture, out value);
            }

            // A crest fit can leave an isolated native-grid sample between raised
            // cells. Fill enclosed depressions before costing the imported soil.
            int crestGapUnits = 0;
            if (crest.Count > 0)
            {
                var horizontal = new int2(1, 0);
                var vertical = new int2(0, 1);
                float start, end;
                ReadGradingEdgeRange(draft.Choices[shoulder * 3 + 2], lengths[shoulder], out start, out end);
                var water = World.GetExistingSystemManaged<WaterSystem>().GetSurfaceData(out var waterReady);
                waterReady.Complete();
                if (!water.isCreated || !water.hasDepths) return "Water data is unavailable. Conduct another plat survey.";
                var corrections = new Dictionary<int2, int>();
                // At a tapered end the unmodified plateau can be one of the
                // banks. It does not appear in the set of raised crest cells.
                var inspect = new HashSet<int2>();
                foreach (int2 seed in crest)
                {
                    inspect.Add(seed+horizontal);
                    if (!dirt) continue;
                    inspect.Add(seed);
                    inspect.Add(seed-horizontal);
                    inspect.Add(seed+vertical);
                    inspect.Add(seed-vertical);
                }
                foreach (int2 pixel in inspect)
                {
                    int2 left = pixel-horizontal;
                    int2 right = pixel + horizontal, below = pixel - vertical, above = pixel + vertical;
                    if ((units.ContainsKey(pixel) && !crest.Contains(pixel)) || !Inside(pixel) ||
                        (!dirt && (!crest.Contains(right) || !crest.Contains(below) || !crest.Contains(above)))) continue;
                    float target=math.min((Height(left)+Height(right))*.5f,(Height(below)+Height(above))*.5f);
                    if (dirt)
                    {
                        target=math.max(target,math.max(math.min(Height(left),Height(right)),math.min(Height(below),Height(above))));
                        target=math.max(target,math.max(math.min(Height(left+vertical),Height(right-vertical)),
                            math.min(Height(left-vertical),Height(right+vertical))));
                    }
                    int fill = (int)Math.Round((target - Height(pixel)) * terrain.scale.y);
                    if (fill <= 0 || fill + (units.TryGetValue(pixel,out int prior) ? prior : 0) >= 2048) continue;
                    float2 point = Point(pixel), offset = point - outline[shoulder];
                    float station = math.dot(offset, along[shoulder]);
                    float depth = CrossGradeVectors(along[shoulder], offset) * math.sign(winding);
                    if (station < start || station > end || depth <= 0 || depth > run ||
                        BlockedAt(point) ||
                        WaterUtils.SampleDepth(ref water, new float3(point.x, 0, point.y)) >= .05f) continue;
                    corrections.Add(pixel, fill);
                    crestGapUnits += fill;
                }
                foreach (var correction in corrections)
                {
                    units[correction.Key] = (units.TryGetValue(correction.Key, out int existing) ? existing : 0) + correction.Value;
                    operation[correction.Key] = shoulder + 1;
                }

                float Height(int2 pixel)
                {
                    float2 point = Point(pixel);
                    return TerrainUtils.SampleHeight(ref terrain, new float3(point.x, 0, point.y)) +
                        (units.TryGetValue(pixel, out int fill) ? fill / terrain.scale.y : 0);
                }
            }
            // A strip can skip a whole row at zero inset. Check both sides
            // together, including untouched samples between surveyed stations.
            // Only bridge local lows enclosed by the same outward fill.
            if (dirt && units.Count>0)
            {
                ReadGradingEdgeRange(draft.Choices[shoulder*3+2],lengths[shoulder],out float s0,out float s1);
                var wet=World.GetExistingSystemManaged<WaterSystem>().GetSurfaceData(out var ready);
                ready.Complete();
                if (!wet.isCreated || !wet.hasDepths) return "Water data is unavailable. Conduct another plat survey.";
                var candidates=new HashSet<int2>();
                var axes=new[]{new int2(1,0),new int2(0,1),new int2(1,1),new int2(1,-1)};
                foreach(var k in units.Keys)
                {
                    var depth=math.abs(CrossGradeVectors(along[shoulder],Point(k)-outline[shoulder]));
                    if(depth>32f) continue;
                    candidates.Add(k);
                    foreach(var axis in axes) { candidates.Add(k-axis); candidates.Add(k+axis); }
                }
                var levels=new Dictionary<int2,float>();
                float Planned(int2 k)
                {
                    if (!levels.TryGetValue(k,out float h))
                    {
                        var p=Point(k);
                        levels[k]=h=TerrainUtils.SampleHeight(ref terrain,new float3(p.x,0,p.y));
                    }
                    return h+(units.TryGetValue(k,out int rise)?rise/terrain.scale.y:0f);
                }
                var patch=new Dictionary<int2,int>();
                float worst=0;
                foreach(var k in candidates)
                {
                    if(!FreePixel(k) || math.any(k<5) || math.any(k>=terrain.resolution.xz-5)) continue;
                    float2 p=Point(k), relative=p-outline[shoulder];
                    float station=math.dot(relative,along[shoulder]);
                    if(station<s0 || station>s1) continue;
                    bool internalBank=LandfillOutwardCornerGrade.InsideRing(outline,p);
                    if(internalBank && !Inside(k)) continue;
                    float h=Planned(k), target=h;
                    foreach(var axis in axes)
                    for(int r=1;r<=4;r++)
                    {
                        var step=axis*r;
                        if(math.length((float2)step/terrain.scale.xz)>16.1f) break;
                        if(!units.ContainsKey(k-step) && !units.ContainsKey(k+step)) continue;
                        if(!internalBank && !units.ContainsKey(k) &&
                            (!units.ContainsKey(k-step) || !units.ContainsKey(k+step))) continue;
                        target=math.max(target,math.min(Planned(k-step),Planned(k+step)));
                    }
                    if(target-h<.12f || BlockedAt(p) ||
                        WaterUtils.SampleDepth(ref wet,new float3(p.x,0,p.y))>=.05f) continue;
                    int rise=(int)math.round((target-h)*terrain.scale.y);
                    if(rise<=0 || rise+(units.TryGetValue(k,out int oldRise)?oldRise:0)>=2048) continue;
                    worst=math.max(worst,target-h);
                    patch[k]=rise;
                }
                foreach(var kv in patch)
                {
                    units[kv.Key]=(units.TryGetValue(kv.Key,out int was)?was:0)+kv.Value;
                    operation[kv.Key]=shoulder+1;
                    crestGapUnits+=kv.Value;
                }
                // Fit a 50 cm cross-level footing before the final pocket check.
                // Keep the actual terrain grid, footprint, and all stock anchors.
                if(exterior.Count>0)
                {
                    LandfillCornerFinish bank;
                    try { bank=LandfillOutwardCornerGrade.BuildSingleShoulder(outline,shoulder,math.sign(winding),exterior,true); }
                    catch(InvalidOperationException error) { return error.Message; }
                    importedUnits+=FitDirtFenceFooting(bank,terrain,units,operation,shoulder,Planned);
                    levels.Clear();
                }
                // The first pass can raise the last low neighbour of a shallow
                // pocket. Evaluate the finished rim synchronously, without
                // propagating fill outside the approved strip.
                // Include the untouched crest-side row. A grade ending on a
                // native plateau need not have imported soil on both sides.
                var rimCandidates=new HashSet<int2>();
                foreach(var entry in units)
                {
                    if(entry.Value<=0 || operation[entry.Key]!=shoulder+1) continue;
                    rimCandidates.Add(entry.Key);
                    foreach(var a in axes) {rimCandidates.Add(entry.Key+a);rimCandidates.Add(entry.Key-a);}
                }
                int pockets=0;
                // A lifted neighbour can expose another closed hollow one cell
                // farther onto the plateau. Bound the blend to two extra rows.
                for(int pass=0;pass<6;pass++)
                {
                    var lifts=new Dictionary<int2,int>();
                    foreach(var k in rimCandidates)
                    {
                        if(math.any(k<3) || math.any(k>=terrain.resolution.xz-3) || !FreePixel(k)) continue;
                        float2 p=Point(k);
                        float station=math.dot(p-outline[shoulder],along[shoulder]);
                        bool inner=LandfillOutwardCornerGrade.InsideRing(outline,p);
                        float margin=inner ? math.length(1f/terrain.scale.xz) : 0f;
                        if(station<s0-margin || station>s1+margin) continue;
                        if(inner && !Inside(k)) continue;
                        if(units.TryGetValue(k,out int existingRise) && (existingRise<=0 || operation[k]!=shoulder+1)) continue;
                        if(math.abs(CrossGradeVectors(along[shoulder],p-outline[shoulder]))>run) continue;
                        float h=Planned(k),rim=float.PositiveInfinity;
                        foreach(var a in axes)
                            rim=math.min(rim,math.min(Planned(k-a*2),Planned(k+a*2)));
                        if(rim-h<.08f || rim-h>.60f) continue;
                        if(BlockedAt(p) ||
                            WaterUtils.SampleDepth(ref wet,new float3(p.x,0,p.y))>=.05f) continue;
                        int lift=(int)math.round((rim-h)*terrain.scale.y);
                        if(lift>0 && lift+(units.TryGetValue(k,out int prev)?prev:0)<2048) lifts[k]=lift;
                    }
                    if(lifts.Count==0) break;
                    foreach(var kv in lifts)
                    {
                        units[kv.Key]=(units.TryGetValue(kv.Key,out int prior)?prior:0)+kv.Value;
                        operation[kv.Key]=shoulder+1;
                        crestGapUnits+=kv.Value;
                        pockets++;
                        if(pass<2)
                        foreach(var axis in axes)
                        {
                            if(LandfillOutwardCornerGrade.InsideRing(outline,Point(kv.Key+axis))) rimCandidates.Add(kv.Key+axis);
                            if(LandfillOutwardCornerGrade.InsideRing(outline,Point(kv.Key-axis))) rimCandidates.Add(kv.Key-axis);
                        }
                    }
                }
                // Keep isolated side returns on native grade. A height sample can
                // influence the rail even when its centre is inside the shoulder.
                var neighbors = completeDraft ?? draft;
                bool fixedStart = FixedGradeNeighbor(neighbors, shoulder, false);
                bool fixedEnd = FixedGradeNeighbor(neighbors, shoulder, true);
                if (exterior.Count>0 && (fixedStart || fixedEnd))
                {
                    var returns=LandfillOutwardCornerGrade.BuildSingleShoulder(outline,shoulder,math.sign(winding),exterior,true).Fence;
                    var axisAlong=along[shoulder];
                    float reach=math.csum(math.abs(axisAlong)/terrain.scale.xz);
                    int saved=0, blended=0;
                    foreach(var cell in units.Keys.ToArray())
                    {
                        if(units[cell]<=1 || !operation.TryGetValue(cell,out int own) || own!=shoulder+1) continue;
                        var point=Point(cell);
                        float distance=math.min(fixedStart && s0>3f?math.dot(point-returns[0],axisAlong):float.MaxValue,
                            fixedEnd && s1<lengths[shoulder]-3f?math.dot(returns[returns.Length-1]-point,axisAlong):float.MaxValue);
                        if(distance<0 || distance>=reach*2 || LandfillOutwardCornerGrade.InsideRing(outline,point)) continue;
                        // Do not carve a notch across the landfill seam after the bank
                        // has already been filled. Blend into the level return footing
                        // over the first two grid widths. Keep the approved outer toe.
                        float across=math.abs(CrossGradeVectors(axisAlong,point-outline[shoulder]));
                        float relief=math.smoothstep(0f,2f*reach,across);
                        int full=(int)math.round((units[cell]-1)*(1f-math.smoothstep(reach*.85f,reach*2,distance)));
                        int reduce=(int)math.round(full*relief);
                        blended+=full-reduce;
                        units[cell]-=reduce;
                        saved+=reduce;
                    }
                    importedUnits-=saved;
                    Mod.log.Info($"RETURN_FOOTING edge={shoulder+1} gridReach={reach:F2} removedFillUnits={saved} seamRetainedUnits={blended}");
                }
                Mod.log.Info($"BANK_REPAIR edge={shoulder+1} samples={patch.Count} deepest={worst:F3} pockets={pockets}");
            }
            importedUnits += crestGapUnits;
            if (shoulder >= 0 && !dirt)
            {
                if (cutByEdge[shoulder] <= 0 || exterior.Count == 0)
                    return $"Hybrid Edge {shoulder + 1} needs a measured inside cut and outside fill.";
                int hybridImport = math.max(0, shoulderWasteUnits - cutByEdge[shoulder]);
                importedUnits += hybridImport;
                shoulderWasteUnits -= hybridImport;
            }
            // Compare cut depths across the actual grid, including the transition
            // to unmodified ground. This excludes pre-existing terrain relief.
            for (int e = 0; e < outline.Length; ++e)
            {
                if (draft.Choices[3*e] != 3 || cutByEdge[e] <= 0) continue;
                int peak = 0, jump = 0, count = 0;
                var directions = new[] { new int2(1,0), new int2(-1,0), new int2(0,1), new int2(0,-1) };
                foreach (var kv in units)
                {
                    if (kv.Value >= 0 || operation[kv.Key] != e+1) continue;
                    count++;
                    peak = math.max(peak, -kv.Value);
                    foreach (var d in directions)
                    {
                        units.TryGetValue(kv.Key+d, out int adjacent);
                        jump = math.max(jump, math.min(0,adjacent)-kv.Value);
                    }
                }
                Mod.log.Info($"INWARD_TRANSITION edge={e+1} samples={count} maxCutM={peak/terrain.scale.y:F3} maxAdjacentCutChangeM={jump/terrain.scale.y:F3} cutUnits={cutByEdge[e]}");
            }
            // A matching millimetre footprint is a reference to one receiver.
            // Independent shoulders run first, then the inward pass. Balance
            // each transfer and require an empty ledger before publishing.
            var pendingCuts = sharedCuts ?? new Dictionary<int3,int>();
            var sourcePlan = sharedCuts == null ? draft : completeDraft ?? draft;
            long movedBetweenPasses = 0;
            var contributions=spread ?? new Dictionary<int,long>();
            var receiverPixels = new HashSet<int2>();
            for (int edge = 0; edge < outline.Length; edge++)
            {
                int treatment = draft.Choices[edge * 3];
                if (treatment != 3 && treatment != 4) continue;
                int cut = cutByEdge[edge] - (edge == shoulder ? shoulderWasteUnits : 0);
                if (cut < 0) return $"Edge {edge + 1} has an invalid waste balance.";
                int shape = draft.Choices[edge*3+1] / DraftWidthCount / DraftRatioBase;
                if(shape==UniformLayout){
                    if(cut>0){
                        if(completeDraft.HasValue && spread==null)return "Uniform spread needs one combined grading plan.";
                        contributions[edge+1]=cut;
                        if(spread!=null)movedBetweenPasses-=cut;
                    }
                    continue;
                }
                if (shape >= 2)
                {
                    foreach (var reference in mounds)
                    {
                        if (reference.Edge != edge) continue;
                        int3 key = reference.Millimetres;
                        bool later = false;
                        foreach (var other in mounds)
                        {
                            if (other.Edge == edge || !other.Millimetres.Equals(key)) continue;
                            int j = other.Edge*3;
                            int kind = sourcePlan.Choices[j];
                            if (kind != 3 && kind != 4) continue;
                            if (sourcePlan.Choices[j+1] / DraftWidthCount / DraftRatioBase != shape)
                                return "Choose the same top shape for every edge sharing a mound.";
                            // The key identifies a group only when its entire ordered footprint matches.
                            var own = new List<int3>();
                            var partner = new List<int3>();
                            foreach (var location in mounds)
                            {
                                if (location.Edge == edge) own.Add(location.Millimetres);
                                if (location.Edge == other.Edge) partner.Add(location.Millimetres);
                            }
                            if (own.Count != partner.Count) return "Shared mound counts differ. Refit both edges.";
                            for (int p = 0; p < own.Count; p++)
                                if (!own[p].Equals(partner[p])) return "Only part of a mound group overlaps. Refit both edges.";
                            if (sharedCuts != null && kind != treatment ? kind == 3 : other.Edge > edge) later = true;
                        }
                        pendingCuts.TryGetValue(key, out int prior);
                        if (prior > int.MaxValue - cut) return "The shared mound exceeds the terrain volume range.";
                        if (later)
                        {
                            pendingCuts[key] = prior + cut;
                            movedBetweenPasses -= cut;
                            cut = 0;
                        }
                        else if (pendingCuts.Remove(key))
                        {
                            movedBetweenPasses += prior;
                            cut += prior;
                            Mod.log.Info($"SHARED_MOUND edge={edge+1} priorUnits={prior} combinedUnits={cut} shape={shape}");
                        }
                        break;
                    }
                }
                if (cut == 0) continue;
                if (DraftUsesPlateau(draft.Choices[edge * 3 + 1]))
                {
                    LandfillGradingMound plateau = default;
                    foreach (var mound in mounds)
                        if (mound.Edge == edge) { plateau = mound; break; }
                    string plateauError;
                    try { plateauError = PlaceReceivingPlateau(system, terrain, plateau, shape, cut, units, receiverPixels, Inside,
                        pixel => operation.Add(pixel, edge + 1)); }
                    catch (InvalidOperationException error) { plateauError = error.Message; }
                    if (plateauError.Length != 0) return $"Edge {edge + 1}. {plateauError}";
                    continue;
                }
                var receivers = new List<(Dictionary<int2, double> Pixels, double Weight, int Capacity)>();
                foreach (var mound in mounds)
                {
                    if (mound.Edge != edge) continue;
                    var pixels = new Dictionary<int2, double>();
                    int2 first = (int2)math.ceil((mound.Center - mound.Radius + terrain.offset.xz) * terrain.scale.xz);
                    int2 last = (int2)math.floor((mound.Center + mound.Radius + terrain.offset.xz) * terrain.scale.xz);
                    double total = 0;
                    for (int z = first.y; z <= last.y; z++)
                    for (int x = first.x; x <= last.x; x++)
                    {
                        var pixel = new int2(x, z);
                        // Parabolic crown tangent to the straight 1:4 flank at 20% of radius.
                        double t = math.distance(Point(pixel), mound.Center) / mound.Radius;
                        double weight = t < .2 ? .9 - 2.5 * t * t : 1 - t;
                        if (weight <= 0) continue;
                        if (!Inside(pixel) || units.ContainsKey(pixel) || !receiverPixels.Add(pixel))
                            return $"A waste mound on Edge {edge + 1} overlaps the perimeter or other grading work.";
                        pixels.Add(pixel, weight);
                        total += weight;
                    }
                    int capacity = (int)Math.Min(int.MaxValue, Math.Floor(total * terrain.scale.y * mound.Radius / 4d));
                    if (capacity <= 0) return $"A waste mound on Edge {edge + 1} has no usable surveyed capacity.";
                    receivers.Add((pixels, total, capacity));
                }
                long available = receivers.Sum(receiver => (long)receiver.Capacity);
                if (cut <= 0 || available < cut)
                {
                    double cellVolume = 1d / ((double)terrain.scale.x * terrain.scale.y * terrain.scale.z);
                    return FormattableString.Invariant($"Edge {edge + 1} measured {cut * cellVolume:F1} m³ of cut and {available * cellVolume:F1} m³ of mound capacity.");
                }
                long accumulatedCapacity = 0;
                int placed = 0;
                foreach (var receiver in receivers)
                {
                    accumulatedCapacity += receiver.Capacity;
                    int share = (int)((decimal)cut * accumulatedCapacity / available) - placed;
                    Mod.log.Info($"MOUND_FIT edge={edge+1} count={receivers.Count} cells={receiver.Pixels.Count} profile=rounded peakRiseM={.9 * share / receiver.Weight / terrain.scale.y:F3} capacityUnits={receiver.Capacity} placedUnits={share}");
                    double weight = 0;
                    int deposited = 0;
                    foreach (var sample in receiver.Pixels)
                    {
                        weight += sample.Value;
                        int target = (int)Math.Round(share * weight / receiver.Weight);
                        if (target > deposited)
                        {
                            units.Add(sample.Key, target - deposited);
                            operation.Add(sample.Key, edge + 1);
                        }
                        deposited = target;
                    }
                    placed += deposited;
                }
                if (placed != cut) return $"The waste move on Edge {edge + 1} could not be balanced.";
            }

            try
            {
                LandfillCornerFinish shoulderFinish = default;
                if (shoulder >= 0)
                {
                    shoulderFinish = LandfillOutwardCornerGrade.BuildSingleShoulder(outline, shoulder, math.sign(winding), exterior, dirt);
                    var area = EntityManager.GetComponentData<LandfillPreparationProject>(site).Area;
                    _ = LandfillOutwardFenceRoute.Read(EntityManager, area, outline, shoulderFinish, singleShoulder: true);
                }
                var raw = LandfillOutwardTerrainPatch.ReadCells(system, units.Keys);
                var cells = new LandfillOutwardGradeCell[units.Count];
                int index = 0;
                foreach (var entry in units.OrderBy(cell => cell.Key.y).ThenBy(cell => cell.Key.x))
                {
                    float2 point = Point(entry.Key);
                    if ((long)raw[entry.Key]+entry.Value > ushort.MaxValue || (long)raw[entry.Key]+entry.Value < 0)
                        return "The grade would exceed the game terrain height range.";
                    cells[index++] = new LandfillOutwardGradeCell {
                        Pixel = entry.Key, Units = entry.Value, RawBefore = raw[entry.Key], Operation = operation[entry.Key],
                        Height = TerrainUtils.SampleHeight(ref terrain, new float3(point.x, 0, point.y))
                    };
                }
                // Mixed plans are smoothed once after merging all neighboring operations.
                if (!completeDraft.HasValue)
                    SmoothCutEnds(cells,outline,draft,mounds,shoulder < 0 ? new List<LandfillCornerFinish>() : new List<LandfillCornerFinish>{shoulderFinish},terrain.scale,terrain.offset);
                if(spread==null && contributions.Count>0){
                    string issue=FitUniformLayer(ref cells,terrain,outline,mounds,contributions);
                    if(issue.Length!=0)return issue;
                }
                if (sharedCuts == null && (pendingCuts.Count != 0 || movedBetweenPasses != 0))
                    return "The shared mound did not balance all contributing edges.";
                string result = ReviewOutwardGround(cells, shoulderFinish, ref terrain, m_OutwardSurveyFeatures, out _, importedUnits + movedBetweenPasses,
                    baselineFromReadback: true);
                if (result.Length == 0)
                {
                    plan = cells;
                    if (shoulder >= 0)
                    {
                        finish = new List<LandfillCornerFinish> { shoulderFinish };
                        if (importedUnits > 0)
                            soil = new List<LandfillGradingTopsoil> { new LandfillGradingTopsoil { Location = shoulder + 1,
                                Volume = importedUnits / ((double)terrain.scale.x * terrain.scale.y * terrain.scale.z) } };
                    }
                    Mod.log.Info($"PLAYER_SIGNED_GRADE_PLAN site={site} cells={plan.Length} cornerCutUnits={string.Join(",", cornerCutByEdge)} " +
                        $"totalCutUnits={cutByEdge.Sum()} cutByEdge={string.Join(",", cutByEdge)} importedUnits={importedUnits} shoulderWasteUnits={shoulderWasteUnits} crestGapUnits={crestGapUnits}");
                }
                return result;
            }
            catch (InvalidOperationException error) { return error.Message; }

            float2 Point(int2 pixel) => (float2)pixel / terrain.scale.xz - terrain.offset.xz;

            bool FreePixel(int2 pixel) => math.all(pixel >= 1) && math.all(pixel < terrain.resolution.xz - 1) &&
                !supports.Any(node => math.all(pixel >= node) && math.all(pixel <= node + 1));

            bool Inside(int2 pixel)
            {
                if (!FreePixel(pixel)) return false;
                float2 point = Point(pixel);
                if (!LandfillOutwardCornerGrade.InsideRing(outline, point)) return false;
                for (int edge = 0; edge < outline.Length; edge++)
                {
                    if (draft.Choices[edge * 3] != 0) continue;
                    float2 delta = point - outline[edge];
                    float station = math.dot(delta, along[edge]);
                    if (station >= -gridClearance && station <= lengths[edge] + gridClearance &&
                        math.abs(CrossGradeVectors(along[edge], delta)) <= gridClearance) return false;
                }
                return true;
            }
        }

        // Last fill-only pass. The earlier shoulder pass cannot see cells inserted
        // by shared joins, fixed-end extensions, or final fence footing adjustments.
        private string RepairJoinedBanks(ref LandfillOutwardGradeCell[] plan,float2[] ring,
            List<LandfillCornerFinish> faces,TerrainHeightData grid,List<LandfillGradingTopsoil> quotes,LandfillPreparationDraft draft)
        {
            var map=plan.ToDictionary(c=>c.Pixel);
            bool mixed=faces.Any(f=>!f.Dirt);
            var dirtOps=new HashSet<int>(faces.Where(f=>f.Dirt).Select(f=>f.Node+1));
            bool Soil(int op)=>!mixed || (op>0 ? dirtOps.Contains(op) :
                op<0 && (dirtOps.Contains(-op)||dirtOps.Contains(op==-1?ring.Length:-op-1)));
            var axes=new[]{new int2(1,0),new int2(0,1),new int2(1,1),new int2(1,-1)};
            var scale=grid.scale;
            float2 Point(int2 k)=>(float2)k/scale.xz-grid.offset.xz;
            var locked=new HashSet<int2>();
            foreach(var p in ring)
            {
                var k=(int2)math.floor((p+grid.offset.xz)*scale.xz);
                for(int i=0;i<2;i++) for(int j=0;j<2;j++) locked.Add(k+new int2(i,j));
            }
            var polygons=new List<List<float2>>();
            var rail=new List<(float2 a,float2 v,float length)>();
            foreach(var face in faces)
            {
                var poly=new List<float2>();
                foreach(var p in face.Surface) poly.Add(p);
                polygons.Add(poly);
                for(int i=1;i<face.Fence.Length;i++){
                    var a=face.Fence[i-1]; var v=face.Fence[i]-a;
                    rail.Add((a,math.normalizesafe(v),math.length(v)));
                }
            }
            float guard=math.length(1f/scale.xz);
            var candidates=new HashSet<int2>(map.Keys);
            foreach(var c in plan)
            foreach(var axis in axes)
                for(int i=1;i<=3;i++) {
                    if(!map.ContainsKey(c.Pixel+axis*i)) candidates.Add(c.Pixel+axis*i);
                    if(!map.ContainsKey(c.Pixel-axis*i)) candidates.Add(c.Pixel-axis*i);
                }
            var wet=World.GetExistingSystemManaged<WaterSystem>().GetSurfaceData(out var ready);
            ready.Complete();
            if(!wet.isCreated || !wet.hasDepths) return "Water data is unavailable for the final grading check.";
            var changes=new Dictionary<int2,LandfillOutwardGradeCell>();
            var added=new Dictionary<int,long>();
            float deepest=0; int skipped=0;
            var missing=new Dictionary<int2,float>();
            // Only blend at a dirt shoulder adjoining a fixed side. Keep the
            // other side of the corner and the footprint of its rail untouched.
            var ends=new List<(int op,float2 node,float2 along)>();
            foreach(var f in faces){
                if(!f.Dirt)continue;
                int i=f.Node,j=(i+1)%ring.Length;
                if(i<0||i>=ring.Length)continue;
                var dir=math.normalizesafe(ring[j]-ring[i]);
                if(FixedGradeNeighbor(draft,i,false))ends.Add((i+1,ring[i],dir));
                if(FixedGradeNeighbor(draft,i,true))ends.Add((i+1,ring[j],-dir));
            }
            float BlendWeight(int op,float2 point){
                float weight=0;
                foreach(var e in ends){
                    if(e.op!=op)continue;
                    var delta=point-e.node;
                    float s=math.dot(delta,e.along);
                    float side=math.length(delta-e.along*s);
                    weight=math.max(weight,math.smoothstep(guard,guard*2,s)*
                        (1f-math.smoothstep(32,48,s))*(1f-math.smoothstep(12,21,side)));
                }
                return weight;
            }
            // A hollow can straddle the original boundary. Include the full
            // return corridor, even where the draft contains no lifted pixels.
            bool InReturn(float2 p)=>LandfillOutwardCornerGrade.InsideRing(ring,p) ||
                polygons.Any(poly=>LandfillOutwardCornerGrade.InsideRing(poly,p));
            foreach(var e in ends){
                var center=(int2)math.round((e.node+grid.offset.xz)*scale.xz);
                var radius=(int2)math.ceil(56f*scale.xz);
                for(int x=-radius.x;x<=radius.x;x++)
                for(int z=-radius.y;z<=radius.y;z++){
                    var key=center+new int2(x,z);
                    var p=Point(key);
                    if(BlendWeight(e.op,p)>0 && InReturn(p)) candidates.Add(key);
                }
            }
            // A diagonal hollow may cross several untouched terrain pixels.
            // Read both native and designed heights, including uneven spans.
            // Only bridge a genuine low point near a fixed shoulder return.
            bool BankSample(int2 key,int op,out float height)
            {
                height=0;
                if(math.any(key<1)||math.any(key>=grid.resolution.xz-1))return false;
                if(map.TryGetValue(key,out var sample)){
                    if(sample.Operation!=op)return false;
                    height=sample.Height+sample.Units/scale.y;
                    return true;
                }
                var pt=Point(key);
                if(!InReturn(pt))return false;
                height=TerrainUtils.SampleHeight(ref grid,new float3(pt.x,0,pt.y));
                return math.isfinite(height);
            }
            int blended=0, pockets=0;
            foreach(var k in candidates)
            {
                if(math.any(k<1)||math.any(k>=grid.resolution.xz-1))continue;
                bool existing=map.TryGetValue(k,out var c);
                if(existing && (!Soil(c.Operation)||c.Units<=0))continue;
                float2 p=Point(k);
                float target=float.NegativeInfinity;
                int owner=existing?c.Operation:0;
                bool bridge=false;
                foreach(var axis in axes)
                for(int r=1;r<=4;r++)
                {
                    var step=axis*r;
                    if(math.length((float2)step/scale.xz)>16.1f)break;
                    bool hasLeft=map.TryGetValue(k-step,out var left);
                    bool hasRight=map.TryGetValue(k+step,out var right);
                    // A native crest is absent from the fill dictionary. Let it
                    // support a low seam, never write to that reference sample.
                    if(!hasLeft || !hasRight)
                    {
                        if(hasLeft==hasRight || r>3)continue;
                        var bank=hasLeft?left:right;
                        if(!Soil(bank.Operation) || (bank.Operation<=0 && !mixed))continue;
                        var refPixel=hasLeft?k+step:k-step;
                        if(math.any(refPixel<1)||math.any(refPixel>=grid.resolution.xz-1))continue;
                        float2 refPoint=Point(refPixel);
                        if(!LandfillOutwardCornerGrade.InsideRing(ring,refPoint))continue;
                        float native=TerrainUtils.SampleHeight(ref grid,new float3(refPoint.x,0,refPoint.y));
                        float planned=bank.Height+bank.Units/scale.y;
                        float crest=math.min(native,planned);
                        float w=BlendWeight(bank.Operation,p);
                        // Use the chord through the surveyed bank and the
                        // shoulder. A plane stays planar. Limit extra fill on
                        // steep profiles and fade back to the ordinary sill.
                        crest+=w*math.min(2.5f,.5f*math.abs(native-planned));
                        if(crest>target){target=crest;bridge=w>0 || mixed;if(!existing)owner=bank.Operation;}
                        continue;
                    }
                    if(!Soil(left.Operation)&&!Soil(right.Operation))continue;
                    float sill=math.min(left.Height+left.Units/scale.y,right.Height+right.Units/scale.y);
                    if(sill<=target)continue;
                    target=sill;
                    bridge=mixed || (BlendWeight(left.Operation,p)>0 && left.Operation==right.Operation);
                    if(!existing)owner=!Soil(left.Operation)?right.Operation:!Soil(right.Operation)?left.Operation:
                        left.Operation==right.Operation?left.Operation:
                        left.Operation<0?left.Operation:right.Operation;
                }
                float3 pos=new float3(p.x,0,p.y);
                float ground=existing?c.Height:TerrainUtils.SampleHeight(ref grid,pos);
                bool pocket=false;
                foreach(var e in ends){
                    if(existing && c.Operation!=e.op)continue;
                    if(math.distancesq(p,e.node)>48f*48f)continue;
                    float w=BlendWeight(e.op,p);
                    if(w<=0 || (!existing && !InReturn(p)))continue;
                    float current=ground+c.Units/scale.y;
                    // The natural bank can end in an open gully, which is
                    // invisible to a closed-basin test. Interpolate along the
                    // edge from the end of the return to the settled shoulder.
                    float station=math.dot(p-e.node,e.along);
                    float lateral=math.length(p-e.node-station*e.along);
                    if(station>6f && station<32f && lateral<16f){
                        var at=p+(32f-station)*e.along;
                        var far=(int2)math.round((at+grid.offset.xz)*scale.xz);
                        if(BankSample(far,e.op,out float bankHeight)){
                            float foot=TerrainUtils.SampleHeight(ref grid,new float3(e.node.x,0,e.node.y));
                            float rise=bankHeight-foot;
                            float u=math.saturate((station-6f)/26f);
                            float plane=foot+rise*(1f-(1f-u)*(1f-u));
                            float correction=math.min(8f,plane-current)*(1f-math.smoothstep(7f,16f,lateral));
                            if(rise>0 && correction>.12f && current+correction>target){
                                target=current+correction;owner=e.op;bridge=true;pocket=true;
                            }
                        }
                    }
                    foreach(var axis in axes){
                        float pitch=math.length((float2)axis/scale.xz);
                        int limit=math.min(6,(int)math.floor(20f/pitch));
                        for(int a=1;a<=limit;a++){
                            if(!BankSample(k-axis*a,e.op,out float ha))break;
                            for(int b=1;b<=limit && (a+b)*pitch<=32f;b++){
                                if(!BankSample(k+axis*b,e.op,out float hb))break;
                                float chord=(ha*b+hb*a)/(a+b);
                                float low=math.min(ha,hb);
                                // A notch draining toward the driveway has no low
                                // point along the fall line. Bridge the concavity
                                // using its two banks only across the original rim.
                                var d=p-e.node;
                                float offset=math.length(d-e.along*math.dot(d,e.along));
                                float across=math.abs(math.dot(math.normalize((float2)axis/scale.xz),e.along));
                                float blend=(1f-math.smoothstep(6f,15f,offset))*(1f-math.smoothstep(.4f,.85f,across));
                                float sill=low>current+.12f?math.min(chord,low+.5f):current;
                                float level=current+w*(math.lerp(sill,math.min(chord,current+4f),blend)-current);
                                if(level>target && level>current+.12f){
                                    target=level;owner=e.op;bridge=true;pocket=true;
                                }
                            }
                        }
                    }
                }
                if(owner==0 || float.IsNegativeInfinity(target))continue;
                float gap=target-ground-c.Units/scale.y;
                if(gap<.12f)continue;
                if(locked.Contains(k)){skipped++;continue;}
                if(!existing && !polygons.Any(poly=>LandfillOutwardCornerGrade.InsideRing(poly,p)) &&
                    !(bridge && LandfillOutwardCornerGrade.InsideRing(ring,p)))continue;
                if(rail.Any(seg=>math.length(p-seg.a-seg.v*math.clamp(math.dot(p-seg.a,seg.v),0f,seg.length))<=guard))continue;
                if(!existing && (OutwardSurveyConflict(m_OutwardSurveyFeatures,p,.5f*guard)!=null ||
                    WaterUtils.SampleDepth(ref wet,pos)>=.05f))continue;
                int lift=(int)math.round(gap*scale.y);
                if(lift>0 && c.Units+lift>=2048 && pocket){
                    Mod.log.Info($"BANK_LIMIT edge={owner} point={p} gapM={gap:F2} units={c.Units} wanted={lift}");
                    lift=2047-c.Units;
                }
                if(lift<=0 || c.Units+lift>=2048 || !quotes.Any(q=>q.Location==owner))continue;
                if(!existing){c.Pixel=k;c.Height=ground;c.Operation=owner;missing[k]=ground;}
                if(bridge)blended++;
                if(pocket)pockets++;
                c.Units+=lift;
                changes[k]=c;
                added.TryGetValue(owner,out long prior);
                added[owner]=prior+lift;
                deepest=math.max(deepest,gap);
            }
            if(missing.Count>0){
                var raw=LandfillOutwardTerrainPatch.ReadCells(World.GetExistingSystemManaged<TerrainSystem>(),missing.Keys);
                foreach(var k in missing.Keys){var c=changes[k];c.RawBefore=raw[k];changes[k]=c;}
            }
            // The first pass reads a snapshot. Adjacent holes can leave one
            // another low, particularly along a diagonal crest. Relax only the
            // repaired strip and its immediate neighbours, with fixed rails.
            var strip=new HashSet<int2>();
            foreach(var c in plan)
                if(c.Operation>0 && ring.Any(pt=>math.distancesq(Point(c.Pixel),pt)<1600f))
                    strip.Add(c.Pixel);
            foreach(var kv in changes){
                map[kv.Key]=kv.Value;
                strip.Add(kv.Key);
                foreach(var axis in axes) {strip.Add(kv.Key+axis);strip.Add(kv.Key-axis);}
            }
            strip.RemoveWhere(k=>!map.ContainsKey(k)||!Soil(map[k].Operation)||map[k].Units<=0||locked.Contains(k)||rail.Any(seg=>{
                float2 v=Point(k)-seg.a;
                return math.length(v-seg.v*math.clamp(math.dot(v,seg.v),0f,seg.length))<=guard;
            }));
            var stepHeights=new Dictionary<int2,int>();
            double smoothUnits=0;
            for(int pass=0;pass<8;pass++){
                stepHeights.Clear();
                foreach(var k in strip){
                    var c=map[k];
                    float h=c.Height+c.Units/scale.y;
                    float target=h;
                    foreach(var axis in axes){
                        if(!map.TryGetValue(k-axis,out var a)||!map.TryGetValue(k+axis,out var b)) continue;
                        float ha=a.Height+a.Units/scale.y,hb=b.Height+b.Units/scale.y;
                        // Interpolate a slope without pulling the lower toe up
                        // to a much steeper adjoining face.
                        target=math.max(target,math.min(.5f*(ha+hb),math.min(ha,hb)+.4f));
                    }
                    int rise=(int)math.round((target-h)*.72f*scale.y);
                    if(rise>0 && rise+c.Units<2048 && rise+c.Units+c.RawBefore<65536 &&
                        quotes.Any(q=>q.Location==c.Operation))stepHeights[k]=rise;
                }
                if(stepHeights.Count==0)break;
                foreach(var pair in stepHeights){
                    var c=map[pair.Key];
                    c.Units+=pair.Value;
                    added.TryGetValue(c.Operation,out long previous);
                    added[c.Operation]=previous+pair.Value;
                    smoothUnits+=pair.Value;
                    changes[pair.Key]=map[pair.Key]=c;
                }
            }
            // At a protected driveway the low cells cannot accept imported
            // fill. Taper the proposed bank down to them instead. Never cut
            // native ground, move a rail, or borrow from another operation.
            foreach(var e in ends){
                var toe=new List<(float2 p,float h)>();
                var center=(int2)math.round((e.node+grid.offset.xz)*scale.xz);
                var radius=(int2)math.ceil(32f*scale.xz);
                for(int x=-radius.x;x<=radius.x;x++)
                for(int z=-radius.y;z<=radius.y;z++){
                    var k=center+new int2(x,z);
                    if(map.ContainsKey(k)||math.any(k<1)||math.any(k>=grid.resolution.xz-1))continue;
                    var p=Point(k);
                    float s=math.dot(p-e.node,e.along);
                    if(s<0||s>24f||math.length(p-e.node-e.along*s)>18f)continue;
                    if(!axes.Any(a=>map.ContainsKey(k+a)||map.ContainsKey(k-a)))continue;
                    toe.Add((p,TerrainUtils.SampleHeight(ref grid,new float3(p.x,0,p.y))));
                }
                if(toe.Count==0)continue;
                int tapered=0;long saved=0;
                foreach(var k in strip){
                    var c=map[k];
                    if(c.Operation!=e.op||c.Units<=1)continue;
                    var p=Point(k);
                    float s=math.dot(p-e.node,e.along);
                    if(s<0||s>48f)continue;
                    float side=math.length(p-e.node-e.along*s);
                    float weight=(1f-math.smoothstep(30f,48f,s))*(1f-math.smoothstep(12f,26f,side));
                    if(weight<=0)continue;
                    float h=c.Height+c.Units/scale.y,limit=h;
                    foreach(var t in toe)limit=math.min(limit,t.h+.48f*math.distance(p,t.p));
                    int trim=math.min((int)c.Units-1,(int)math.round((h-limit)*weight*scale.y));
                    if(trim<=0)continue;
                    c.Units-=trim;
                    changes[k]=map[k]=c;
                    saved+=trim;tapered++;
                }
                // A minimum over driveway toe samples leaves a sharp valley
                // where their influence meets. Fair the final heights, with
                // immutable native, rail and access samples as boundary values.
                int relaxed=0;
                for(int pass=0;pass<12;pass++){
                    stepHeights.Clear();
                    foreach(var k in strip){
                        var c=map[k];
                        if(c.Operation!=e.op||c.Units<=0)continue;
                        float2 p=Point(k);
                        float along=math.dot(p-e.node,e.along);
                        float lateral=math.length(p-e.node-e.along*along);
                        float w=math.smoothstep(1f,8f,along)*(1f-math.smoothstep(34f,48f,along))*
                            (1f-math.smoothstep(15f,26f,lateral));
                        if(w<=0)continue;
                        float sum=0;int n=0;
                        foreach(var axis in axes){
                            if(!BankSample(k-axis,e.op,out float a)||!BankSample(k+axis,e.op,out float b))continue;
                            sum+=(a+b)*.5f;n++;
                        }
                        if(n<2)continue;
                        float diff=sum/n-(c.Height+c.Units/scale.y);
                        int delta=(int)math.round(math.clamp(diff,-.65f,.85f)*w*.68f*scale.y);
                        delta=math.clamp(delta,1-(int)c.Units,math.min(2047,65535-(int)c.RawBefore)-(int)c.Units);
                        if(delta!=0)stepHeights[k]=delta;
                    }
                    if(stepHeights.Count==0)break;
                    foreach(var pair in stepHeights){
                        var c=map[pair.Key];
                        c.Units+=pair.Value;
                        changes[pair.Key]=map[pair.Key]=c;
                        saved-=pair.Value;
                        relaxed++;
                    }
                }
                Mod.log.Info($"RETURN_FAIR edge={e.op} adjustments={relaxed}");
                if(saved!=0){
                    added.TryGetValue(e.op,out long previous);
                    added[e.op]=previous-saved;
                    Mod.log.Info($"RETURN_TAPER edge={e.op} fixed={toe.Count} eased={tapered} savedM3={saved/((double)scale.x*scale.y*scale.z):F3}");
                }
            }
            Mod.log.Info($"JOINED_BANK_BLEND strip={strip.Count} fixedJoinCells={blended} pocketCells={pockets} extraM3={smoothUnits/((double)scale.x*scale.y*scale.z):F3}");
            foreach(var e in ends){
                var profile=new List<string>();
                for(int s=0;s<=36;s+=3){
                    float2 pt=e.node+e.along*s;
                    var key=(int2)math.round((pt+grid.offset.xz)*scale.xz);
                    profile.Add(BankSample(key,e.op,out float h)?$"{s}m={h:F1}{(changes.ContainsKey(key)?"*":"")}":"-");
                }
                Mod.log.Info($"RETURN_HEIGHT edge={e.op} {string.Join(" ",profile)}");
            }
            if(changes.Count>0){
                var cells=changes.Values.ToArray();
                string issue=ReviewOutwardGround(cells,default,ref grid,m_OutwardSurveyFeatures,out _,cells.Sum(c=>(long)c.Units),true);
                if(issue.Length!=0)return issue;
                foreach(var c in cells)map[c.Pixel]=c;
                plan=map.Values.OrderBy(c=>c.Pixel.y).ThenBy(c=>c.Pixel.x).ToArray();
            }
            double density=(double)scale.x*scale.y*scale.z;
            foreach(var item in added){
                int i=quotes.FindIndex(q=>q.Location==item.Key);
                var q=quotes[i];q.Volume+=item.Value/density;quotes[i]=q;
                Mod.log.Info($"JOINED_BANK_SOIL operation={item.Key} extraM3={item.Value/density:F3}");
            }
            Mod.log.Info($"JOINED_BANK_REPAIR cells={changes.Count} new={missing.Count} protectedNodes={skipped} deepestM={deepest:F3} addedM3={added.Values.Sum()/density:F3}");
            return "";
        }

        private static string PlaceReceivingPlateau(TerrainSystem system, TerrainHeightData terrain, LandfillGradingMound mound,
            int shape, int cut, Dictionary<int2, int> units, HashSet<int2> receiverPixels, Func<int2, bool> inside, Action<int2> record)
        {
            // Fit a circular or capsule-shaped summit, broadest first. No writes on failure.
            bool oval = shape == OblongPadLayout;
            if (shape == PlateauLayout) return Fit(6f, 4, float2.zero, 0f);
            foreach (float fraction in new[] { .72f, .60f, .48f, .36f, .24f })
            {
                float major = mound.Radius * fraction;
                if (major < 6f) break;
                float minor = oval ? major * .74f : major;
                for (int direction = 0; direction < (oval ? 4 : 1); direction++)
                {
                    float angle = direction * math.PI * .25f;
                    float2 axis = new float2(math.cos(angle), math.sin(angle));
                    if (Fit(minor, 6, axis, major - minor).Length == 0) return "";
                }
            }
            return "No level " + (oval ? "oblong" : "round") + " pad fits the waste and terrain at 1:6. Try another destination.";

            string Fit(float padRadius, int ratio, float2 axis, float halfSpan)
            {
                float DistanceFromSpine(float2 v) => math.length(v - axis * math.clamp(math.dot(v, axis), -halfSpan, halfSpan));
                if (cut <= 0 || mound.Radius <= padRadius) return "There is too little measured waste or space to build the flat pad.";
                int2 first = (int2)math.ceil((mound.Center - mound.Radius + terrain.offset.xz) * terrain.scale.xz);
                int2 last = (int2)math.floor((mound.Center + mound.Radius + terrain.offset.xz) * terrain.scale.xz);
                int2 size = last - first + 1;
                // The landfill contributes a spatially varying offset above the raw heightmap.
                // Fit absolute elevations on the visible surface, then write only the delta.
                float2 spacing = 1f / terrain.scale.xz;
                float shoulderStart = padRadius + math.cmax(spacing);
                float datum = TerrainUtils.SampleHeight(ref terrain,new float3(mound.Center.x,0,mound.Center.y));
                var samples = new List<(int2 Pixel, int Base, int Drop, bool Pad, int Limit)>();
                int low = 0, high = ushort.MaxValue, padSamples = 0;
                float toe = mound.Radius - halfSpan - math.min(2f, .5f * math.cmax(1f / terrain.scale.xz));
                int liftLimit = (int)math.floor((toe - shoulderStart) * terrain.scale.y / ratio);
                if (liftLimit <= 0) return "Insufficient tie-in room.";
                for (int z = first.y; z <= last.y; z++)
                for (int x = first.x; x <= last.x; x++)
                {
                    var pixel = new int2(x, z);
                    float distance = DistanceFromSpine((float2)pixel / terrain.scale.xz - terrain.offset.xz - mound.Center);
                    if (distance >= mound.Radius - halfSpan) continue;
                    if (!inside(pixel) || units.ContainsKey(pixel) || receiverPixels.Contains(pixel))
                        return "The flat-pad mound overlaps a grading section or protected boundary.";
                    float2 p = (float2)pixel / terrain.scale.xz - terrain.offset.xz;
                    int baseline = 16384 + (int)math.round((TerrainUtils.SampleHeight(ref terrain, new float3(p.x,0,p.y))-datum)*terrain.scale.y);
                    // All corners of cells intersecting the pad must be level for interpolation.
                    float support = math.length(math.max(0f,math.abs(p-mound.Center)-spacing));
                    bool pad = (halfSpan == 0f && support <= padRadius) || distance <= shoulderStart;
                    int drop = pad ? 0 : (int)math.round((distance - shoulderStart) * terrain.scale.y / ratio);
                    if (pad)
                    {
                        low = Math.Max(low, baseline);
                        padSamples++;
                    }
                    // Cap the added thickness toward the perimeter. A downhill toe
                    // must not force the entire summit down to the lowest outer sample.
                    int limit = math.clamp((int)math.floor((toe - distance)*terrain.scale.y/ratio),0,liftLimit);
                    if (distance <= padRadius + 14f) high = Math.Min(high, baseline + drop + limit);
                    samples.Add((pixel, baseline, drop, pad, limit));
                }
                if (padSamples < 4 || high < low || Volume(low) > cut || Volume(high) < cut)
                    return $"The measured waste does not fit a {2 * padRadius} m flat pad with a fill-only 1:{ratio} shoulder.";

                // Find the highest level crest that fits the available native height units.
                while (low < high)
                {
                    int middle = low + (high - low + 1) / 2;
                    if (Volume(middle) <= cut) low = middle;
                    else high = middle - 1;
                }
                int leftover = checked(cut - (int)Volume(low));
                var fill = new Dictionary<int2, int>();
                var shoulder = samples.Where(s=>!s.Pad && low>=s.Drop+s.Base && low-s.Drop-s.Base<s.Limit)
                    .OrderBy(s=>math.hash(s.Pixel)).ToArray();
                int remainder=leftover;
                foreach (var sample in samples)
                {
                    int amount = math.clamp(low - sample.Drop - sample.Base,0,sample.Limit);
                    if (amount > 0) fill.Add(sample.Pixel, amount);
                }
                // Raising the summit one native step would raise both pad and shoulder.
                // Share the remaining units evenly across just the shoulder, respecting toe clearance.
                for(int pass=0;pass<2 && leftover>0;pass++)
                {
                    foreach(var s in shoulder)
                    {
                        fill.TryGetValue(s.Pixel,out int current);
                        if(current>=s.Limit)continue;
                        fill[s.Pixel]=current+1;
                        if(--leftover==0)break;
                    }
                }
                Mod.log.Info($"PAD_BALANCE remainder={remainder} shoulder={shoulder.Length} unplaced={leftover}");
                if (leftover != 0 || fill.Values.Sum()!=cut) return "The measured waste cannot exactly fill the flat pad on this terrain grid.";
                Mod.log.Info($"PAD_FIT center={mound.Center} radius={mound.Radius:F2} top={2*(padRadius+halfSpan):F2}x{2*padRadius:F2} axis={axis} rise={(low-16384)/terrain.scale.y:F3} ratio={ratio} units={cut}");
                foreach (var sample in samples) receiverPixels.Add(sample.Pixel);
                foreach (var cell in fill)
                {
                    units.Add(cell.Key, cell.Value);
                    record(cell.Key);
                }
                return "";

                long Volume(int top)
                {
                    long total = 0;
                    foreach (var sample in samples) total += math.clamp(top - sample.Drop - sample.Base,0,sample.Limit);
                    return total;
                }
            }
        }
    }
}
