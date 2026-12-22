import type { Edge, EdgeChoice, GradingProfiles, MapPoint } from "./landfill-grading-draft-model";
import { curveRuns } from "./landfill-curve-runs";
import type { PlatFeature, SurveyBounds } from "./landfill-plat-survey";
import { hybridEndBlend, hybridHeightChange, prepareTerrainStationIndex, terrainSampleOffsets } from "./landfill-hybrid-profile";
import { edgeGradeRuns, getZones, inside, measuredHybrid, sectionCount, slopeOutsideSurvey } from "./landfill-grading-draft-model";
import { fixedFaceJoin, insideCornerCut, reviewCornerReservations } from "./landfill-corner-reserve";
import { fenceHitsPlat, moundHitsPlat, platBlockers, platFeatureName } from "./landfill-plat-survey";
import type { CornerFinish, ExteriorCornerShape, ExteriorTransitionPlan } from "./landfill-exterior-corner";

type GradingChoices = Readonly<Partial<Record<number, EdgeChoice>>>;
type Cell = { isolatedEnd?: "start" | "end"; edge: number; i: number; j: number; corner?: number; exterior?: true; crestFill?: true; units: number; inward: boolean };
type ExteriorTerrainPlan = {
    joins: readonly ExteriorTransitionPlan[];
    baselineHeight: (x: number, z: number) => number | undefined;
};

export function measuredHybridWork(changes: readonly { edge: number; region: number; units: number }[], edge: number) {
    return changes.some(cell => cell.edge === edge && cell.units < 0) &&
        changes.some(cell => cell.edge === edge && cell.units > 0 && cell.region !== 13);
}

// Match the native shoulder envelope: the deepest cell in an eight-metre
// band sets both ends of the toe, with returns to the stock perimeter.
export function reviewShoulderFence(edge: Edge, points: readonly MapPoint[], features: readonly PlatFeature[]) {
    if (!points.length) return { issue: "No measured shoulder fill." };
    const local = points.map(([x, z]) => {
        const dx = x - edge.start[0], dz = z - edge.start[1];
        return [dx * edge.along[0] + dz * edge.along[1], -dx * edge.inward[0] - dz * edge.inward[1]];
    });
    const clearance = 1.5;
    const first = Math.min(...local.map(point => point[0])) - clearance;
    const last = Math.max(...local.map(point => point[0])) + clearance;
    if (first <= 0 || last >= edge.length) return { trimStart: first <= 0, trimEnd: last >= edge.length, issue: "The replacement fence reaches a stock corner anchor." };
    const bands = Math.max(1, Math.min(12, Math.ceil((last - first) / 8)));
    const step = (last - first) / bands;
    const depths = Array<number>(bands + 1).fill(0);
    for (const [station, offset] of local) {
        const band = Math.min(bands - 1, Math.floor((station - first) / step));
        depths[band] = Math.max(depths[band], offset + clearance);
        depths[band + 1] = Math.max(depths[band + 1], offset + clearance);
    }
    const at = (station: number, depth: number): MapPoint => [
        edge.start[0] + station * edge.along[0] - depth * edge.inward[0],
        edge.start[1] + station * edge.along[1] - depth * edge.inward[1],
    ];
    const fence = [at(first, 0), ...depths.map((depth, band) => at(first + band * step, depth)), at(last, 0)];
    for (let i = 1; i < fence.length; i++) {
        const [x, z] = fence[i - 1], [endX, endZ] = fence[i];
        const steps = Math.max(1, Math.ceil(Math.hypot(endX - x, endZ - z)));
        const nearby = features.filter(feature => {
            const padding = .5 + Math.max(4, feature.terrainBlendWidth ?? 0);
            return feature.minX < Math.max(x, endX) + padding && feature.maxX > Math.min(x, endX) - padding &&
                feature.minZ < Math.max(z, endZ) + padding && feature.maxZ > Math.min(z, endZ) - padding;
        });
        for (let station = 0; station <= steps; station++) {
            const fraction = station / steps;
            const point: MapPoint = [x + (endX - x) * fraction, z + (endZ - z) * fraction];
            const blocker = nearby.find(feature => fenceHitsPlat(point, feature));
            if (blocker) return { fence, trimStart: i === 1 || i === 2, trimEnd: i >= fence.length - 2,
                issue: `The replacement fence reaches ${platFeatureName(blocker)}.` };
        }
    }
    return { fence, issue: "" };
}
const clamp = (value: number) => Math.max(0, Math.min(1, value));
const supportBlendCells = 2;
const exteriorCutTolerance = .125;
type OutwardProfileFit = (inset: number) => number | undefined;
const outwardProfileFits = new WeakMap<readonly number[], Map<string, OutwardProfileFit | undefined>>();

export function* sampleOutwardCrest(samples: readonly number[], start: number, end: number, ratio: number, spacing: number, maxRun = 48) {
    const bands = new Map<number, Map<number, { heightSum: number; count: number }>>();
    // A fractional last strip can contain no complete grid transect on an
    // oblique side. Divide the selected span evenly, without sampling past it.
    const span = end - start;
    const bandCount = Math.max(1, Math.floor(span / Math.max(4, spacing * 2)));
    const width = span > 0 ? span / bandCount : Math.max(4, spacing * 2);
    yield* prepareTerrainStationIndex(samples);
    let checked = 0;
    for (const offset of terrainSampleOffsets(samples, start, end)) {
        if (checked++ % 64 === 0) yield;
        const station = samples[offset], inset = samples[offset + 1], height = samples[offset + 2];
        if (station < start || station >= end || Math.abs(inset) > maxRun || !Number.isFinite(height)) continue;
        const band = Math.min(bandCount - 1, Math.floor((station - start) / width));
        const cells = bands.get(band) ?? new Map<number, { heightSum: number; count: number }>();
        const slot = Math.round(inset / spacing);
        const sum = cells.get(slot) ?? { heightSum: 0, count: 0 };
        sum.heightSum += height;
        sum.count++;
        cells.set(slot, sum);
        bands.set(band, cells);
    }
    const fits = new Map<number, OutwardProfileFit>();
    let cached = outwardProfileFits.get(samples);
    if (!cached) {
        cached = new Map();
        outwardProfileFits.set(samples, cached);
    }
    for (const [band, cells] of bands) {
        yield;
        const heights = [...cells].map(([slot, { heightSum, count }]): [number, number] =>
            [slot, heightSum / count]).sort(([first], [second]) => first - second);
        const key = `${ratio}/${spacing}/${maxRun}:${heights.join(",")}`;
        if (!cached.has(key)) {
            const fit = yield* fitOutwardProfile(new Map(heights), ratio, spacing, maxRun);
            // The survey remains reusable while the player tries several slopes.
            if (cached.size >= 2048) cached.delete(cached.keys().next().value);
            cached.set(key, fit);
        }
        const fit = cached.get(key);
        if (fit) fits.set(band, fit);
    }
    const sample = (station: number, inset: number) => {
        const band = (station - start) / width - .5;
        const a = Math.floor(band), b = a + 1;
        const first = fits.get(a)?.(inset), second = fits.get(b)?.(inset);
        const t = clamp(band - a);
        return first === undefined ? second : second === undefined ? first : first + (second - first) * t;
    };
    const missing: [number, number][] = [];
    for (let band = 0; band < bandCount; band++) {
        if (fits.has(band)) continue;
        const from = start + band * width, to = Math.min(end, from + width);
        const previous = missing[missing.length - 1];
        if (previous && Math.abs(previous[1] - from) < .001) previous[1] = to;
        else missing.push([from, to]);
    }
    return { sample, complete: bands.size > 0 && missing.length === 0, missing };
}

function* fitOutwardProfile(heights: ReadonlyMap<number, number>, ratio: number, spacing: number, maxRun: number) {
    const elevation = (inset: number) => {
        const at = inset / spacing;
        const lo = Math.floor(at), fraction = at - lo;
        const a = heights.get(lo);
        if (fraction < .00001) return a;
        const b = heights.get(lo + 1);
        return a === undefined || b === undefined ? undefined : a + (b - a) * fraction;
    };
    const grade = 1 / ratio;
    const blends = [4, 6, 8, 10, 12, 16, 20];
    const rim = elevation(0);
    if (rim === undefined) return;
    for (let crest = Math.ceil(8 / spacing) * spacing; crest <= maxRun - 8; crest += spacing) {
        const top = elevation(crest), next = elevation(crest + 4), plateau = elevation(crest + 8);
        if (top === undefined || next === undefined || plateau === undefined || top - rim < 2 ||
            Math.abs(next - top) > .6 || Math.abs(plateau - top) > .96) continue;
        const crestHeight = top;
        const topGrade = Math.max(0, (next - crestHeight) / 4);
        for (const upper of blends) for (const lower of blends) {
            yield;
            const upperDrop = upper * (topGrade + grade) / 2;
            let outside: ReturnType<typeof toeAt>;
            for (let toe = -maxRun + 4; toe <= -spacing / 2; toe++) {
                const candidate = toeAt(toe);
                if (!candidate || !outside || candidate.error < 0 || outside.error > 0) {
                    outside = candidate;
                    continue;
                }
                let low = toe - 1, high = toe;
                for (let step = 0; step < 8; step++) {
                    const middle = (low + high) / 2;
                    if ((toeAt(middle)?.error ?? 1) > 0) high = middle;
                    else low = middle;
                }
                const end = (low + high) / 2;
                const fit = toeAt(end);
                if (!fit) break;
                const target = (inset: number) => {
                    if (inset > crest || inset < end) return undefined;
                    const distance = crest - inset, remaining = inset - end;
                    if (distance <= upper) return top - topGrade * distance - (grade - topGrade) * distance ** 2 / (2 * upper);
                    if (remaining <= lower) return fit.height + fit.grade * remaining + (grade - fit.grade) * remaining ** 2 / (2 * lower);
                    return top - upperDrop - grade * (distance - upper);
                };
                let fillOnly = true;
                for (let inset = end; inset < crest && fillOnly; inset += Math.min(1, spacing / 2)) {
                    const before = elevation(inset), proposed = target(inset);
                    fillOnly = before !== undefined && proposed !== undefined && before - proposed <= .25;
                }
                if (fillOnly) return target;
                outside = candidate;
            }

            function toeAt(inset: number) {
                const height = elevation(inset), below = elevation(inset - 4);
                if (height === undefined || below === undefined) return;
                const toeGrade = Math.max(0, (height - below) / 4);
                const main = (crestHeight - height - upperDrop - lower * (grade + toeGrade) / 2) / grade;
                if (main < 0) return;
                return { height, grade: toeGrade, error: inset + upper + main + lower - crest };
            }
        }
    }
}

function collectTotals(cells: readonly Cell[], unitVolume: number) {
    let cut = 0, shoulderFill = 0;
    for (const cell of cells) {
        if (cell.inward) cut += cell.units;
        else shoulderFill += cell.units;
    }
    cut *= unitVolume;
    shoulderFill *= unitVolume;
    return { cut, shoulderFill, surplus: Math.max(0, cut - shoulderFill), shortfall: Math.max(0, shoulderFill - cut) };
}

/** Sample one signed height change per native grid cell and account for corner strips before edge bodies. */
export function calculateGradingEarthwork(...args: Parameters<typeof sampleGradingEarthwork>) {
    const samples = sampleGradingEarthwork(...args);
    for (;;) {
        const sample = samples.next();
        if (sample.done) return sample.value;
    }
}

type InwardSample = {depth:number; height:number; ratio?:number; straight?:boolean; maxEndCut?:number; curveReturn?:boolean};
// Lower high spots only in the two return strips. Work on finished elevations,
// not on the cut depths, and never cross the untapered design surface.
// Propagate the low toe across the end, rather than averaging a narrow
// notch into an otherwise high bank. Only deepen approved end cuts, never
// exceed the straight design or modify the fixed apron and interior.
export function* gradeEndEnvelope(cells:Map<string,Cell>,scale:number,step:MapPoint,sections:Map<number,Map<string,InwardSample>>){
    const queue:Cell[]=[];
    let visits=0;
    for(const c of cells.values()){
        if(++visits%128===0)yield;
        if(c.inward && c.isolatedEnd)queue.push(c);
    }
    const pending=new Set(queue);
    for(let i=0;i<queue.length;i++){
        if(i%32===0)yield;
        const c=queue[i],band=sections.get(c.edge),here=band?.get(c.i+','+c.j);
        pending.delete(c);
        if(!band || !here?.maxEndCut || here.straight || c.units>=here.maxEndCut)continue;
        let cut=c.units;
        const adjacent:Cell[]=[];
        for(let x=-1;x<=1;x++)for(let z=-1;z<=1;z++){
            if(!x&&!z)continue;
            const key=(c.i+x)+','+(c.j+z),n=cells.get(key),sample=band.get(key);
            if(!sample || n && (!n.inward || n.edge!==c.edge))continue;
            if(n?.isolatedEnd)adjacent.push(n);
            const run=Math.hypot(x*step[0],z*step[1]);
            const rise=run/Math.max(3,here.ratio||3);
            cut=Math.max(cut,Math.round((here.height-sample.height-rise)*scale)+(n?.units??0));
        }
        if(cut<=c.units)continue;
        c.units=Math.min(here.maxEndCut,cut);
        for(const n of adjacent)if(!pending.has(n)){pending.add(n);queue.push(n);}
    }
}

export function* lowerIsolatedReturns(cells:Map<string,Cell>, scale:number, sections:Map<number,Map<string,InwardSample>>) {
    const ends:Cell[]=[];
    let visited=0;
    for(const c of cells.values()){
        if(++visited%128===0) yield;
        if(c.inward && c.isolatedEnd) ends.push(c);
    }
    for(let pass=0;pass<10;pass++){
        const updates=new Map<Cell,number>();
        for(const c of ends){
            if(++visited%32===0) yield;
            const section=sections.get(c.edge), here=section?.get(c.i+','+c.j);
            if(!section || !here?.maxEndCut || here.straight || here.maxEndCut<=c.units) continue;
            let sum=0, weight=0;
            for(let x=-1;x<=1;x++) for(let z=-1;z<=1;z++){
                if(!x&&!z) continue;
                const key=(c.i+x)+','+(c.j+z), other=cells.get(key), sample=section.get(key);
                if(!sample || !other?.inward || other.edge!==c.edge) continue;
                const w=x&&z?1:2;
                sum+=w*(sample.height*scale-other.units);
                weight+=w;
            }
            if(weight<6) continue;
            const lower=Math.min(here.maxEndCut, Math.round(here.height*scale-sum/weight));
            if(lower>c.units) updates.set(c,lower);
        }
        if(!updates.size) break;
        for(const [c,units] of updates) c.units=units;
    }
}
export function* easeInwardCuts(cells:Map<string,Cell>,scale:number,step:MapPoint,eligible:(edge:number)=>boolean,
    sections?:Map<number,Map<string,InwardSample>>) {
    const queue:Cell[]=[];
    const pending=new Set<Cell>();
    const directions=[[1,0],[-1,0],[0,1],[0,-1],[1,1],[-1,1],[1,-1],[-1,-1]]
        .map(([x,z])=>({x,z,limit:Math.max(1,Math.floor(scale*Math.hypot(x*step[0],z*step[1])*.5))}));
    let work=0;
    for(const cell of cells.values()){
        if(++work%64===0) yield;
        if(cell.inward && eligible(cell.edge)){ queue.push(cell); pending.add(cell); }
    }
    for(let i=0;i<queue.length;i++){
        if(i%32===0) yield;
        const c=queue[i];
        pending.delete(c);
        let allowed=c.units;
        const section=sections?.get(c.edge), here=section?.get(c.i+','+c.j);
        for(const d of directions){
            const n=cells.get((c.i+d.x)+","+(c.j+d.z));
            const outside=section?.get((c.i+d.x)+","+(c.j+d.z));
            let limit=here?.straight && outside?.straight ? Infinity : d.limit;
            // Along the normal keep at least 10% rise where present. Never
            // deepen a pre-existing hollow, or demand a fill to remove it.
            if(here && outside){
                const run=here.depth-outside.depth;
                const distance=Math.hypot(d.x*step[0],d.z*step[1]);
                const rise=here.height-outside.height;
                if (c.isolatedEnd && Math.abs(run) <= distance * .35) {
                    // A raised spot needs a deeper cut to finish level with
                    // its neighbor. Keep the original cap at protected pixels.
                    const excess = n?.inward && n.edge===c.edge ? Math.max(0,rise-run/(here.ratio||4)) : 0;
                    limit = Math.max(1, Math.floor(scale * (distance / 3 + excess)));
                }
                // A steep stock bank can rise much faster than the side blend.
                // Allow the extra cut along its normal, including oblique grid
                // links. Keep lateral steps bounded and the uphill profile rising.
                if(here.ratio && run>distance*.20){
                    limit=Math.max(limit,Math.floor(scale*(rise-run/here.ratio)));
                }
                if(run>=.89*distance){
                    limit=Math.min(limit,Math.max(0,Math.floor(scale*(rise-.10*run))));
                }
            }
            // A steep existing face can require a much larger cut on the high
            // side. A fixed delta in removed volume puts the ridge back. Limit
            // the finished drop instead, leaving the lower support untouched.
            if(here?.curveReturn && outside && (!n || n.inward && n.edge===c.edge)){
                const distance=Math.hypot(d.x*step[0],d.z*step[1]);
                const rise=here.height-outside.height;
                if(rise>0)limit=Math.max(limit,Math.floor(scale*(rise-(here.depth>outside.depth ? .10*distance : 0))));
            }
            if(here?.curveReturn && outside?.curveReturn && !n && outside.maxEndCut===0){
                // Leave a 1:3 lateral tie-in against the higher fixed bank.
                // The toe can still rise at the requested normal grade.
                const distance=Math.hypot(d.x*step[0],d.z*step[1]);
                if(outside.height>=here.height-.05)
                    limit=Math.min(limit,Math.max(0,Math.round(scale*(distance/3+here.height-outside.height))));
            }
            // A ray can jump to a different section of the curved bank.
            // Never let that change carve a narrow cleft between two returns.
            // Bound removal itself as well as finished heights, including where
            // a protected or unsampled cell interrupts the terrain strip.
            if(here?.curveReturn && c.isolatedEnd){
                const length=Math.hypot(d.x*step[0],d.z*step[1]);
                // Allow a deep cut into a high stock face when its finished
                // elevation still meets the lower toe. Compare actual levels.
                const rise=outside ? here.height-outside.height : 0;
                limit=Math.min(limit,Math.max(0,Math.floor(scale*(length/2+rise))));
            }
            allowed=Math.min(allowed,(n?.inward?n.units:0)+limit);
        }
        if(allowed>=c.units) continue;
        c.units=allowed;
        for(const d of directions){
            const n=cells.get((c.i+d.x)+","+(c.j+d.z));
            if(n?.inward && eligible(n.edge) && (n.units>allowed || here?.curveReturn) && !pending.has(n)){
                queue.push(n); pending.add(n);
            }
        }
    }
    for(const c of queue) if(!c.units) cells.delete(c.i+','+c.j);
}

export function* sampleGradingEarthwork(outline: readonly MapPoint[], edges: readonly Edge[], choices: GradingChoices,
    profiles?: GradingProfiles, features?: readonly PlatFeature[], bounds?: SurveyBounds, joinedOutwardNode?: number,
    exteriorTerrain?: ExteriorTerrainPlan, connectOutwardCrest = false) {
    if (!profiles?.terrain || !features || !bounds || edges.length !== outline.length) return;
    const [cellArea, scale, samples, grid] = profiles.terrain;
    if (!grid || !Array.isArray(grid.origin) || grid.origin.length !== 2 || !grid.origin.every(Number.isFinite) ||
        !Array.isArray(grid.step) || grid.step.length !== 2 || !grid.step.every(step => Number.isFinite(step) && step > 0) ||
        !Array.isArray(grid.cornerHeights) || grid.cornerHeights.length !== edges.length ||
        Math.abs(grid.step[0] * grid.step[1] - cellArea) >= .001) return;
    const bends=curveRuns(edges);
    const straight={...choices};
    for(const i of bends.keys()) delete straight[i];
    const review = reviewCornerReservations(edges, straight, profiles, 3);
    const joins = new Map(exteriorTerrain?.joins.map(join => [join.node, join]));
    if (exteriorTerrain && (joinedOutwardNode !== undefined || joins.size !== exteriorTerrain.joins.length ||
        exteriorTerrain.joins.some(join => review.pairs[join.node]?.exteriorMaterial !== join.material)))
        return;
    const active = edges.filter(edge => choices[edge.index] && choices[edge.index]?.treatment !== "keep");
    if (!active.length || review.status === "blocked") return;
    const byEdge = edges.map(edge => profiles.filter(row => row[0] === edge.index).sort((a, b) => a[1] - b[1]));
    if (byEdge.some(rows => !rows.length)) return;
    const cornerHeights = edges.map(({ index }) => {
        const observed = grid.cornerHeights[index];
        const previous = byEdge[(index + edges.length - 1) % edges.length];
        return observed != null && Number.isFinite(observed) ? observed : (previous[previous.length - 1][3] + byEdge[index][0][3]) / 2;
    });
    const maxRun = grid.surveyRun ?? 48;
    const observedHeights = grid.cornerHeights.filter(height => height != null && Number.isFinite(height)).length;
    const radius = Math.sqrt(cellArea / 2);
    const { origin, step } = grid;
    const featureRows = new Map<number, PlatFeature[]>();
    function rowFeatures(j: number) {
        let row = featureRows.get(j);
        if (!row) {
            const z = origin[1] + j * step[1];
            row = features!.filter(feature => {
                const padding = radius + Math.max(4, feature.terrainBlendWidth ?? 0);
                return z + padding > feature.minZ && z - padding < feature.maxZ;
            });
            featureRows.set(j, row);
        }
        return row;
    }
    const protectedFeatures = new Set(features.filter(feature => feature.kind === 6 || feature.kind === 13));
    const keptEdges = edges.filter(edge => !choices[edge.index] || choices[edge.index]?.treatment === "keep");
    const inSurvey = ([x, z]: MapPoint) => x >= bounds.minX && x <= bounds.maxX && z >= bounds.minZ && z <= bounds.maxZ;
    const gridPoint = (i: number, j: number): MapPoint => [grid.origin[0] + i * grid.step[0], grid.origin[1] + j * grid.step[1]];
    const gridIndex = ([x, z]: MapPoint): MapPoint =>
        [Math.round((x - grid.origin[0]) / grid.step[0]), Math.round((z - grid.origin[1]) / grid.step[1])];
    // The terrain height at an area node interpolates these four pixels, from the lower grid index.
    const cornerSupports = outline.map(([x, z]): MapPoint =>
        [Math.floor((x - grid.origin[0]) / grid.step[0]), Math.floor((z - grid.origin[1]) / grid.step[1])]);
    const supports = new Set(cornerSupports.flatMap(([x, z]) =>
        [`${x},${z}`, `${x + 1},${z}`, `${x},${z + 1}`, `${x + 1},${z + 1}`]));
    const cache = new Map<string, { held: boolean; cutHeld:boolean; blockers: string[] }>();
    function protection(i: number, j: number) {
        const key = `${i},${j}`;
        const cached = cache.get(key);
        if (cached) return cached;
        const point = gridPoint(i, j);
        const onKeptEdge = keptEdges.some(edge => {
            const dx = point[0] - edge.start[0], dz = point[1] - edge.start[1];
            const along = edge.along[0] * dx + edge.along[1] * dz;
            const across = edge.inward[0] * dx + edge.inward[1] * dz;
            return along >= -radius && along <= edge.length + radius && Math.abs(across) <= radius;
        });
        const hits = rowFeatures(j).filter(feature => moundHitsPlat(point, radius, [feature], 4));
        const result = { held: supports.has(key) || onKeptEdge || hits.some(feature => protectedFeatures.has(feature)),
            // An inside cut may enter the native smoothing apron, but keep
            // the entire support pixel and one metre clear of the actual lot.
            cutHeld: supports.has(key) || onKeptEdge || hits.some(feature => feature.kind === 18 || protectedFeatures.has(feature) &&
                (feature.kind !== 13 || !feature.polygon?.length ||
                 moundHitsPlat(point,radius,[{...feature,terrainBlendWidth:0}],1))),
            blockers: hits.filter(feature => !protectedFeatures.has(feature)).map(platFeatureName) };
        cache.set(key, result);
        return result;
    }

    const held = new Set<string>();
    const blockers = new Set<string>();
    const cells = new Map<string, Cell>();
    const sections=new Map<number,Map<string,InwardSample>>();
    const apronLimits=new Map<string,number>();
    const perEdge = [];
    for (const edge of active) {
        yield;
        const { index, length } = edge;
        const choice = choices[index]!;
        const bend=bends.get(index);
        if(bend){
            // A single owner, slope, terrain packet and waste destination. The closest
            // point on the actual chain wins where normal strips overlap.
            if(index!==bend.first || choice.treatment!=="inward" || !choice.ratio || choice.section) return;
            const ratio=choice.ratio, chain=edges.filter(e=>bends.get(e.index)===bend)
                .sort((a,b)=>(a.index-index+edges.length)%edges.length-(b.index-index+edges.length)%edges.length);
            const nearest=new Map<string,{i:number;j:number;depth:number;rise:number;station:number;owner:number}>();
            const heights=new Map<string,number>();
            const covered=new Set<number>();
            let along=0,visited=0;
            const consider=(i:number,j:number,depth:number,rise:number,station:number,owner:number)=>{
                const key=i+","+j;
                if(depth>0 && depth<=maxRun && depth<(nearest.get(key)?.depth??Infinity))
                    nearest.set(key,{i,j,depth,rise,station,owner});
            };
            for(const part of chain){
                const data=samples[part.index];
                if(!data?.length) return;
                for(let k=0;k<data.length;k+=4){
                    if(++visited%128===0)yield;
                    const s=data[k],d=data[k+1];
                    if(d<=0)continue;
                    const [i,j]=gridIndex([part.start[0]+s*part.along[0]+d*part.inward[0],
                        part.start[1]+s*part.along[1]+d*part.inward[1]]);
                    heights.set(i+","+j,data[k+2]);
                    consider(i,j,d,data[k+3],along+s,part.index);
                }
                const prev=edges[(part.index+edges.length-1)%edges.length];
                if(part.index!==index && prev.along[0]*part.inward[0]+prev.along[1]*part.inward[1]>.001){
                    const fan=grid.cornerGround, rim=grid.cornerHeights[part.index];
                    if(!fan?.length || rim==null)return;
                    for(let k=0;k<fan.length;k+=3){
                        if(++visited%256===0)yield;
                        const i=fan[k],j=fan[k+1], [x,z]=gridPoint(i,j);
                        const dx=x-part.start[0], dz=z-part.start[1];
                        if(dx*prev.along[0]+dz*prev.along[1]<0 || dx*part.along[0]+dz*part.along[1]>0 ||
                            dx*part.inward[0]+dz*part.inward[1]<=0)continue;
                        heights.set(i+","+j,fan[k+2]);
                        consider(i,j,Math.hypot(dx,dz),fan[k+2]-rim,along,part.index);
                    }
                }
                along+=part.length;
            }
            // Measure across the two terminal normals in world space. On tight
            // concave bends the winning strip can jump several stations in one cell.
            // Limit the lateral change in cut to 1:3, rounding both ends of the
            // ramp. Keep the selected profile wherever the full cut fits.
            const lateralRoom=(point:MapPoint, end:MapPoint, normal:MapPoint)=>{
                const x=point[0]-end[0], z=point[1]-end[1];
                const d=Math.max(0,x*normal[0]+z*normal[1]);
                return Math.hypot(x-d*normal[0],z-d*normal[1]);
            };
            const first=chain[0], last=chain[chain.length-1];
            // A terminal normal through the rim used to force a zero cut exactly
            // at the fence bend. Roll the bank around that vertex, staying inside
            // the two surveyed strips. Never take a shoulder or a support pixel.
            const returns=new Map<string,number>();
            // At an outward neighbour, round only inside the existing curve.
            // The shoulder solver owns all samples beyond that line.
            for(const [key,p] of nearest){
                if(++visited%128===0)yield;
                const endDistance=Math.min(p.station,along-p.station);
                const adjacent=p.station<along/2?(index+edges.length-1)%edges.length:(last.index+1)%edges.length;
                if(choices[adjacent]?.treatment==="outward" && endDistance<40)
                    returns.set(key,36*(1-endDistance/40)**2);
            }
            for(const start of [true,false]){
                const node=start?index:(last.index+1)%edges.length;
                const neighbor=edges[start?(index+edges.length-1)%edges.length:node];
                const kind=choices[neighbor.index]?.treatment??"keep";
                const data=samples[neighbor.index];
                // The native outward crest fitter can add inside pixels after
                // preview. Never borrow that strip or its far-end transition.
                if(!data?.length || kind!=="keep" || bends.has(neighbor.index))continue;
                const center=edges[node].start, radius=Math.min(56,neighbor.length*.92);
                for(let k=0;k<data.length;k+=4){
                    if(++visited%128===0)yield;
                    const s=data[k], d=data[k+1];
                    if(d<=0 || Math.hypot(start?neighbor.length-s:s,d)>=radius)continue;
                    const [i,j]=gridIndex([neighbor.start[0]+s*neighbor.along[0]+d*neighbor.inward[0],
                        neighbor.start[1]+s*neighbor.along[1]+d*neighbor.inward[1]]);
                    const [x,z]=gridPoint(i,j);
                    if(Math.hypot(x-center[0],z-center[1])>=radius)continue;
                    const guard=protection(i,j);
                    if(guard.held || guard.blockers.length || !inSurvey([x,z]) || cells.has(i+","+j))continue;
                    heights.set(i+","+j,data[k+2]);
                    if(!nearest.has(i+","+j))consider(i,j,d,data[k+3],start?0:along,neighbor.index);
                }
                for(const [key,c] of nearest){
                    if(++visited%128===0)yield;
                    const [x,z]=gridPoint(c.i,c.j);
                    // Keep the full design cut across the node. Fade both value
                    // and gradient to zero at the protected edge of the return.
                    const r=Math.max(0,1-Math.hypot(x-center[0],z-center[1])/radius);
                    const room=radius*r*r*(3-2*r)*1.65;
                    if(room>0)returns.set(key,Math.max(room,returns.get(key)??0));
                }
            }
            const issues=new Set<string>();
            for(const [key,{i,j,depth,rise,station,owner}] of nearest){
                if(++visited%48===0)yield;
                const point=gridPoint(i,j);
                if(!inside(outline,...point))continue;
                const cut=rise-depth/ratio;
                if(!(cut>0))continue;
                // Blend toward the shallower design at each end separately.
                // Keep the far end of a short unchanged bank clear of its next shoulder.
                const taper=(id:number)=>Math.max(3,ratio,choices[id]?.ratio??0);
                const startRatio=taper((index+edges.length-1)%edges.length);
                const endRatio=taper((last.index+1)%edges.length);
                const returnRatio=owner===(index+edges.length-1)%edges.length?startRatio:
                    owner===(last.index+1)%edges.length?endRatio:ratio;
                const extra=(returns.get(key)??0)/Math.max(3,returnRatio);
                const side=Math.min(lateralRoom(point,first.start,first.inward)/startRatio,
                        lateralRoom(point,last.end,last.inward)/endRatio);
                const ramp=bends.get(owner)===bend ? Math.hypot(extra,side) : extra;
                const soft=Math.min(cut*.5,Math.max(...step));
                const eased=ramp<soft ? ramp*ramp/(2*soft) : ramp-soft/2;
                const tail=Math.max(0,cut-eased+soft/2);
                const units=Math.round(scale*(tail<soft ? cut-tail*tail/(2*soft) : eased));
                if(!(units>0))continue;
                const guard=protection(i,j);
                if(guard.cutHeld){held.add(key);continue;}
                if(!inSurvey(point)||depth>maxRun-Math.max(...step))issues.add("Survey boundary");
                for(const name of guard.blockers) issues.add(name);
                if(cells.has(key)){issues.add("Curve overlaps another grade");continue;}
                covered.add(owner);
                cells.set(key,{i,j,edge:index,units,inward:true});
            }
            // Let the bank lose its steep stock face. Limiting differences of
            // cut alone pins the upper cells to the steep rise at the fixed toe.
            // Only supply samples in the surveyed return, never the interior.
            const band=new Map<string,InwardSample>();
            for(const [key,p] of nearest){
                if(++visited%128===0)yield;
                if(!returns.has(key)||!heights.has(key))continue;
                // The envelope must respect the lateral fade on borrowed ground.
                // Reapplying the full profile here left a step at the last sample.
                const design=Math.max(0,Math.round(scale*(p.rise-p.depth/ratio)));
                const maxEndCut=bends.get(p.owner)===bend ? design :
                    Math.min(design,Math.round(scale*returns.get(key)!/Math.max(3,ratio)));
                const prior=cells.get(key);
                if(prior?.edge===index && prior.inward && prior.units>maxEndCut){
                    if(maxEndCut>0)prior.units=maxEndCut;
                    else cells.delete(key);
                }
                band.set(key,{height:heights.get(key)!,depth:p.depth,ratio,maxEndCut,curveReturn:true});
                // Use the same finished-height envelope as isolated ends without
                // adding another construction stage or changing the curve owner.
                const cell=cells.get(key);
                if(cell?.edge===index && cell.inward)cell.isolatedEnd=p.station<along/2?"start":"end";
            }
            // Include the stationary side of the join in the height stencil.
            // A missing neighbour used to act like empty space, letting a deep
            // cut end abruptly beside the unmodified shoulder. Never cut these
            // fixed samples or use them to extend the approved grading area.
            const fan=grid.cornerGround;
            if(band.size && fan)for(let k=0;k<fan.length;k+=3){
                if(++visited%128===0)yield;
                const i=fan[k],j=fan[k+1],key=i+","+j;
                if(band.has(key)||cells.has(key))continue;
                for(const [dx,dz] of [[1,0],[-1,0],[0,1],[0,-1]]){
                    const source=band.get((i+dx)+","+(j+dz));
                    if(!source?.curveReturn || !source.maxEndCut)continue;
                    band.set(key,{height:fan[k+2],depth:source.depth,ratio,maxEndCut:0,curveReturn:true});
                    break;
                }
            }
            if(band.size)sections.set(index,band);
            if(chain.some(e=>!covered.has(e.index)))issues.add("Incomplete curved slope");
            for(const issue of issues) blockers.add(issue);
            perEdge.push({edge:index,stationsM:[0,bend.length],blockers:[...issues]});
            continue;
        }
        const terrain = samples[index];
        if (terrain) yield* prepareTerrainStationIndex(terrain);
        const run = edgeGradeRuns(edge, choice, profiles);
        const peak = edgeGradeRuns(edge, choice, profiles, "maximum");
        const hybridFit = measuredHybrid(edge, choice, profiles);
        if (choice.treatment === "hybrid" && !hybridFit?.complete) {
            const ranges = hybridFit?.missing.map(([from, to]) => `${Math.round(from)} to ${Math.round(to)} m`).join(", ");
            blockers.add(`Edge ${index + 1} cannot match the Hybrid slope to both sides of the crest${ranges ? ` at ${ranges}` : ""}. Try Find a buildable subsection.`);
            continue;
        }
        if (!choice.ratio || !run || !peak || !terrain?.length || Math.max(peak.innerRun, peak.outerRun) > maxRun) return;
        const count = sectionCount(edge);
        const start = (choice.section?.[0] ?? 0) * length / count;
        const end = (choice.section?.[1] ?? count) * length / count;
        const fitCrest = connectOutwardCrest && choice.treatment === "outward"
            ? yield* sampleOutwardCrest(terrain, start, end, choice.ratio, Math.max(...grid.step), maxRun) : undefined;
        const endpointMargin = choice.section && (choice.section[0] > 0 || choice.section[1] < count) ? Math.min(3, (end - start) * .12) : 0;
        const next = (index + 1) % edges.length;
        const left = review.starts[index] ?? 0, right = review.ends[index] ?? 0;
        const endpoints = byEdge[index], first = endpoints[0], last = endpoints[endpoints.length - 1];
        const startJoin = joins.get(index), endJoin = joins.get(next);
        const exteriorBank = choice.treatment === "outward" || choice.treatment === "hybrid";
        const joinsStart = exteriorBank && start === 0 && (joinedOutwardNode === index || !!startJoin && !startJoin.needsDifferentSections);
        const joinsEnd = exteriorBank && (choice.section?.[1] ?? count) === count &&
            (joinedOutwardNode === next || !!endJoin && !endJoin.needsDifferentSections);
        const startTie = joinsStart ? startJoin?.tieIns[1].required ?? left : 0;
        const endTie = joinsEnd ? endJoin?.tieIns[0].required ?? right : 0;
        const sideJoin = (node: number, before: boolean) => {
            const neighbor = edges[before ? (index + edges.length - 1) % edges.length : next];
            const cosine = -edge.along[0] * neighbor.along[0] - edge.along[1] * neighbor.along[1];
            return fixedFaceJoin(before ? review.pairs[node].first : review.pairs[node].second,
                end - start, Math.max(peak.innerRun, peak.outerRun), cosine);
        };
        // Trimmed sections still belong to the chosen neighboring grades.
        const fixed = (i: number) => ["keep", "wall"].includes(choices[i]?.treatment ?? "keep");
        const fixedStart = fixed((index + edges.length - 1) % edges.length);
        const fixedEnd = fixed(next);
        const leftFace = fixedStart && !joinsStart && start === 0 ? sideJoin(index, true) : undefined;
        const rightFace = fixedEnd && !joinsEnd && (choice.section?.[1] ?? count) === count ? sideJoin(next, false) : undefined;
        // Recover short reserves as corner cuts only. Longer omitted stretches
        // remain outside the design. Mirror the limits in PrepareSignedGrade.
        const recoverStart = choice.treatment==="inward" && fixedStart && start<=16;
        const recoverEnd = choice.treatment==="inward" && fixedEnd && length-end<=16;
        // On a nearly straight continuation the building blend runs along
        // the bank. Stopping at its rectangular end leaves a raised tooth.
        // Keep the true lot clearance (cutHeld) and ease back to the node.
        const parallel=(other:Edge)=>edge.along[0]*other.along[0]+edge.along[1]*other.along[1]>.94;
        const straightStart=recoverStart && !start && parallel(edges[(index+edges.length-1)%edges.length]);
        const straightEnd=recoverEnd && end>=length-.01 && parallel(edges[next]);
        const cutStart = recoverStart ? 0 : start, cutEnd = recoverEnd ? length : end;
        // Inward returns own only their end pixels. Cuts between them keep the selected ratio.
        const span = end - start - 2 * endpointMargin;
        const inwardReturn = (s: number, depth: number, run: number) => {
            const atStart = s <= (start + end) / 2;
            const face = atStart ? leftFace : rightFace;
            const distance = atStart ? s - cutStart : cutEnd - s;
            const toNode = atStart ? recoverStart : recoverEnd;
            const trimmed = atStart ? start > 0 : (choice.section?.[1] ?? count) < count;
            // Stretch the end transition sideways while leaving a straight strip
            // of the fitted span at full grade. Keep the actual depth scale.
            const join = face ?? (trimmed ? fixedFaceJoin("keep", span, run, 0) : undefined);
            if (!join || !(span > 0) || !(run > 0)) return undefined;
            const width = Math.min(span * .45, Math.max(join.width * 2, run * 1.55));
            const t = clamp((distance - (face || toNode ? 0 : endpointMargin)) / width);
            // Reach the straight face sooner. The existing lateral cut limiter
            // bounds the first step against the untouched end of the bank.
            const weight = t*t*(3-2*t);
            if (weight >= 1 && s>=start && s<end) return undefined;
            return { side: atStart ? "start" as const : "end" as const, node: atStart ? index : next, weight };
        };
        const returnBlend = exteriorBank && choice.section && (fixedStart || fixedEnd)
            ? fixedFaceJoin("keep", end - start - 2 * endpointMargin,
                Math.max(12, peak.innerRun, peak.outerRun), 0) : undefined;
        if (startTie + endTie >= end - start) return;
        const peakRise = Math.max(peak.innerRun, peak.outerRun) * (choice.treatment === "hybrid" ? 2 : 1) / choice.ratio;
        const peakProfile: GradingProfiles = [[index, (start + end) / 2, peakRise, 0, 0]];
        const surveyProfile = hybridFit ? profiles : peakProfile;
        const footprint = platBlockers(edge, choice, [], features, surveyProfile).map(platFeatureName);
        const peakZones = getZones([edge], { [index]: choice }, [], surveyProfile);
        const geometry = slopeOutsideSurvey(outline, peakZones, maxRun);
        if (geometry) footprint.push(geometry);
        if (peakZones.some(zone => zone.points.some(point => !inSurvey(point)))) footprint.push("Survey boundary");
        const edgeBlockers = new Set(footprint);
        if (fitCrest && !fitCrest.complete) {
            const stations = fitCrest.missing.map(([from, to]) => `${Math.round(from)}–${Math.round(to)} m`).join(", ");
            edgeBlockers.add(`Edge ${index + 1} has a section without a measured crest-to-toe fit${stations ? ` at ${stations}` : ""}`);
        }
        // Some legacy surveys have placeholder zero rim offsets. Never
        // infer a different rim for every point along the same cross-section.
        const rimBins = new Map<number,{distance:number;rim:number}>();
        if(choice.treatment==="inward"){
            let seen=0;
            const section=new Map<string,InwardSample>();
            sections.set(index,section);
            for(const k of terrainSampleOffsets(terrain,cutStart,cutEnd)){
                if(++seen%128===0) yield;
                const bin=Math.floor(terrain[k]/8),distance=Math.abs(terrain[k+1]);
                const rim=terrain[k+2]-terrain[k+3];
                const s=terrain[k], depth=terrain[k+1];
                if(depth>=-Math.max(...step)*1.5 && depth<=peak.innerRun+Math.max(...step)*2){
                    const [x,z]=gridIndex([edge.start[0]+s*edge.along[0]+depth*edge.inward[0],
                        edge.start[1]+s*edge.along[1]+depth*edge.inward[1]]);
                    const straight=!inwardReturn(s,depth,run.innerRun);
                    section.set(x+","+z,{depth,height:terrain[k+2],ratio:choice.ratio,straight});
                }
                if(distance<=Math.max(...step) && Number.isFinite(rim) && distance<(rimBins.get(bin)?.distance??Infinity))
                    rimBins.set(bin,{distance,rim});
            }
        }
        let checked = 0;
        for (const offset of terrainSampleOffsets(terrain, cutStart, cutEnd)) {
            if (checked++ % 32 === 0) yield;
            const station = terrain[offset], inset = terrain[offset + 1], height = terrain[offset + 2];
            if (station < cutStart || station >= cutEnd) continue;
            const beyondBody = station < start || station >= end;
            const insideLot = inset > 0, depth = Math.abs(inset);
            const onJoinedBank = !insideLot && (joinsStart && station < startTie || joinsEnd && length - station < endTie);
            const atStart = joinsStart && station < startTie;
            const bankJoin = onJoinedBank ? (atStart ? startJoin : endJoin) : undefined;
            const bankProfile = atStart ? first : last;
            const bankProgress = onJoinedBank ? clamp((atStart ? station : length - station) / (atStart ? startTie : endTie)) : 1;
            const endpointRun = bankJoin?.runs[atStart ? 1 : 0] ?? Math.max(1, bankProfile[2] - bankProfile[4]) * choice.ratio;
            // Corner interiors still require the joint fit. Straight outward banks use the sampled crest
            // up to the protected corner reserves.
            const useCrest = fitCrest && (leftFace || station >= left) && (rightFace || length - station >= right) && !onJoinedBank;
            const fitted = useCrest ? fitCrest.sample(station, inset) : undefined;
            if (useCrest && fitted === undefined) continue;
            const hybridBand = hybridFit?.at(station);
            if (hybridFit && !hybridBand) continue;
            const hybridDelta = hybridBand ? hybridHeightChange(height, inset, choice.ratio, hybridBand) : undefined;
            const crestFill = insideLot && (fitted !== undefined || !!run.outward || (hybridDelta ?? 0) > 0);
            const inward = insideLot && !crestFill;
            const limit = fitted === undefined ? (insideLot ? run.outward?.inset ?? run.innerRun :
                run.outerRun * bankProgress + endpointRun * (1 - bankProgress)) : maxRun;
            // Only interior subsection stops need the obstacle setback. A fixed
            // neighbor uses the full station range, with room for the fence anchor.
            const endDistance = Math.min(joinsStart || leftFace || recoverStart ? Infinity : station - start - endpointMargin,
                joinsEnd || rightFace || recoverEnd ? Infinity : end - station - endpointMargin);
            if (!insideLot && ((leftFace && station <= 2) || (rightFace && length - station <= 2))) continue;
            if (depth <= .05 || depth >= limit || endDistance <= 0) continue;
            const point: MapPoint = [edge.start[0] + station * edge.along[0] + inset * edge.inward[0],
                edge.start[1] + station * edge.along[1] + inset * edge.inward[1]];
            const [i, j] = gridIndex(point);
            if (inside(outline, ...gridPoint(i, j)) !== insideLot) continue;
            const key = `${i},${j}`;
            const protectionAtCell = protection(i, j);
            const insideCut = inward && choice.treatment === "inward";
            // The extra isolated return extends beyond the fitted straight slope.
            // Leave the building's terrain blend intact there, including the
            // pixel shared with the fitted end. Native leveling wins on it.
            if (beyondBody && (!insideCut || !inSurvey(point) || protectionAtCell.blockers.length)) continue;
            if (insideCut && protectionAtCell.held &&
                // Use the same native building apron for full and trimmed ends.
                ((recoverStart && !straightStart && station <= Math.max(start,16) + radius) ||
                 (recoverEnd && !straightEnd && station >= Math.min(end,length-16) - radius))) {
                held.add(key);
                continue;
            }
            if (insideCut ? protectionAtCell.cutHeld : protectionAtCell.held) {
                held.add(key);
                continue;
            }
            let corner = onJoinedBank && bankJoin ? bankJoin.node :
                station < Math.max(left, leftFace?.width ?? 0) ? index :
                length - station < Math.max(right, rightFace?.width ?? 0) ? next : undefined;
            let taper = hybridDelta !== undefined
                ? hybridEndBlend(endDistance, end - start - 2 * endpointMargin, hybridDelta)
                : clamp((limit - depth) / 4) * (choice.section ? clamp(endDistance / 3) : 1);
            const fixedDistance = Math.min(fixedStart && !leftFace ? station - start - endpointMargin : Infinity,
                fixedEnd && !rightFace ? end - station - endpointMargin : Infinity);
            if (returnBlend && Number.isFinite(fixedDistance)) {
                // Use one blend across the entire hybrid profile to avoid a
                // dip at the change from cut to fill. Never increase the cut.
                const weight = returnBlend.weight(fixedDistance, hybridDelta === undefined ? -inset : 0);
                taper = Math.min(taper, weight * (hybridDelta === undefined ? clamp((limit - depth) / 4) : 1));
            }
            const isolated = insideCut ? inwardReturn(station, depth, limit) : undefined;
            if (beyondBody && !isolated) continue;
            if (!insideCut) taper *= (leftFace?.weight(station, -inset) ?? 1) * (rightFace?.weight(length - station, -inset) ?? 1);
            if (inward && choice.treatment === "inward" && !leftFace && !rightFace) {
                if (left > 0 && review.localInwardJoins.has(index)) taper *= clamp(station / left);
                if (right > 0 && review.localInwardJoins.has(next)) taper *= clamp((length - station) / right);
            }
            let targetRim = run.outerRise;
            if (corner !== undefined) {
                const atStart = corner === index;
                const progress = bankJoin ? bankProgress : (atStart ? leftFace : rightFace) ? 1 :
                    clamp((atStart ? station : length - station) / (atStart ? left : right));
                const toe = (atStart ? first : last)[4];
                const joinedHeight = bankJoin?.rimHeights[atStart ? 1 : 0] ?? cornerHeights[corner];
                targetRim = run.outerRise * progress + (joinedHeight - toe) * (1 - progress);
                const [x, z] = cornerSupports[corner];
                taper *= clamp(Math.max(0, x - i, i - x - 1, z - j, j - z - 1) / supportBlendCells);
            }
            if (inward && (choice.treatment === "hybrid" || choice.treatment === "inward")) {
                const firstHalf = station <= (start + end) / 2;
                const other = edges[firstHalf ? (index + edges.length - 1) % edges.length : next];
                const neighbor = choices[other.index];
                if (neighbor) {
                    const n = sectionCount(other);
                    const otherGap = !neighbor.section ? 0 : other.length *
                        (firstHalf ? n - neighbor.section[1] : neighbor.section[0]) / n;
                    const adjusted = insideCornerCut(choice.treatment, neighbor.treatment,
                        firstHalf ? start : length - end, otherGap,
                        (firstHalf ? station - start : end - station) - endpointMargin,
                        end - start - 2 * endpointMargin, run.innerRun,
                        -edge.along[0] * other.along[0] - edge.along[1] * other.along[1], taper);
                    if (adjusted !== undefined) {
                        corner = firstHalf ? index : next;
                        taper = adjusted;
                    }
                }
            }
            if(inward && choice.treatment==="inward"){
                // Column 3 is relative to the rim, column 2 to ground 24 m
                // outside. Anchor to the actual lip rather than excavating a
                // trench against the protected boundary on raised sites.
                const bin=station/8-.5, k=Math.floor(bin), f=bin-k;
                const a=rimBins.get(k)?.rim, b=rimBins.get(k+1)?.rim;
                const rim=a===undefined?b??0:b===undefined?a:a+(b-a)*f;
                if(Number.isFinite(rim)) targetRim=Math.max(targetRim,rim);
                // A trimmed inward slope still needs a rounded tie-in at both
                // stops. Treat these as inside returns, with no exterior fill.
                if (isolated) {
                    taper = Math.min(taper, isolated.weight);
                    corner = isolated.node;
                    if(protectionAtCell.held && (isolated.side==="start"?straightStart:straightEnd)){
                        // Ease over three blend widths. At the driveway the
                        // native surface pulled a shorter ramp over 0.5 m high.
                        const u=clamp((isolated.side==="start"?station:length-station)/Math.min(48,span*.45));
                        apronLimits.set(key,Math.round(Math.max(0,height-targetRim-inset/choice.ratio)*scale*u*u*(3-2*u)));
                    }
                }
            }
            const target = fitted ?? targetRim + inset / choice.ratio;
            if (isolated && insideCut) {
                const sample = sections.get(index)?.get(key);
                if (sample) sample.maxEndCut = Math.round(Math.max(0, height - target) * scale);
            }
            const rawUnits = Math.round(Math.max(0, hybridDelta !== undefined ? Math.abs(hybridDelta) :
                inward ? height - target : target - height) * taper * scale);
            if (!rawUnits) continue;
            const nearProtected = [-1, 0, 1].some(dx => [-1, 0, 1].some(dz => protection(i + dx, j + dz)[insideCut ? "cutHeld" : "held"]));
            // Inward cuts already obey the unchanged pixels in easeInwardCuts.
            // Halving the next row as well leaves a raised shelf at the toe.
            const units = nearProtected && !insideCut ? Math.round(rawUnits / 2) : rawUnits;
            if (!units) continue;
            const cellBlockers = inSurvey(point) ? protectionAtCell.blockers : [...protectionAtCell.blockers, "Survey boundary"];
            for (const name of cellBlockers) edgeBlockers.add(name);
            const previous = cells.get(key);
            if(previous && bends.has(previous.edge)){edgeBlockers.add("Curve overlaps another grade");continue;}
            if (previous && previous.inward !== inward) {
                if (!crestFill && !previous.crestFill) return;
                edgeBlockers.add(`The Edge ${index + 1} grade and Edge ${previous.edge + 1} crest tie-in overlap`);
                continue;
            }
            if (!previous || units > previous.units) cells.set(key, { edge: index, i, j, corner, units, inward, isolatedEnd: isolated?.side,
                ...(crestFill ? { crestFill: true } : {}) });
        }
        for (const name of edgeBlockers) blockers.add(name);
        perEdge.push({ edge: index, stationsM: [start, end], blockers: [...edgeBlockers] });
    }
    // Ease only the planned cut. A survey station just outside the editable
    // strip (including a held pixel) has zero cut. Propagate that constraint
    // inwards without changing the underlying terrain or any mound cells.
    if (active.some(e=>choices[e.index]?.treatment==="inward")) {
        yield* lowerIsolatedReturns(cells,scale,sections);
        yield* gradeEndEnvelope(cells,scale,step,sections);
        // Blend the whole return into the fixed toe, including gaps beside a building.
        // Solve against final heights. Back off excessive cuts in hollows too.
        // The cell accounting below prices the revised cut before fitting mounds.
        for(let pass=0;pass<12;pass++){
            const next=new Map<Cell,number>();
            let visited=0;
            for(const c of cells.values()){
                if(++visited%128===0)yield;
                if(!c.inward || !c.isolatedEnd)continue;
                const band=sections.get(c.edge), here=band?.get(c.i+","+c.j);
                if(!band || !here?.maxEndCut || here.straight)continue;
                let total=0,weight=0;
                for(let dx=-1;dx<=1;dx++)for(let dz=-1;dz<=1;dz++){
                    if(!dx&&!dz)continue;
                    const key=(c.i+dx)+","+(c.j+dz),sample=band.get(key),neighbor=cells.get(key);
                    if(!sample || neighbor&&!neighbor.inward)continue;
                    const w=dx&&dz?1:2;
                    total+=w*(sample.height*scale-(neighbor?.units??0));weight+=w;
                }
                if(weight>=8)next.set(c,Math.max(1,Math.min(here.maxEndCut,Math.round(.3*c.units+.7*(here.height*scale-total/weight)))));
            }
            for(const [c,n] of next)c.units=n;
        }
        yield* easeInwardCuts(cells,scale,step,k=>choices[k]?.treatment==="inward",sections);
        for(const c of cells.values()) if(bends.has(c.edge))delete c.isolatedEnd;
    }
    // Join two inward banks across a short convex end. Sample the end
    // itself as well as both wings, including ground missed by trimmed cuts.
    // Keep its perimeter fixed. Charge each changed pixel to one return.
    for(const mid of keptEdges){
        const n=edges.length, a=edges[(mid.index+n-1)%n], b=edges[(mid.index+1)%n];
        const left=choices[a.index], right=choices[b.index];
        if(n<4 || mid.length>52 || left?.treatment!=="inward" || right?.treatment!=="inward" ||
            !left.ratio || !right.ratio || !samples[mid.index]?.length)continue;
        const dot=(p:MapPoint,q:MapPoint)=>p[0]*q[0]+p[1]*q[1];
        if(dot(a.along,mid.inward)>=-.3 || dot(b.along,mid.inward)<=.3)continue;
        const gapA=a.length*(1-(left.section?.[1]??sectionCount(a))/sectionCount(a));
        const gapB=b.length*(right.section?.[0]??0)/sectionCount(b);
        if(Math.max(gapA,gapB)>Math.min(48,mid.length+5))continue;
        const reach=Math.min(80,maxRun), seen=new Set<string>();
        const joinCuts=new Map<string,{cell:Cell; prior:number; level:number; strip:number; weight:number}>();
        const softMin=(x:number,y:number)=>Math.min(x,y)-Math.max(0,3-Math.abs(x-y))**2/12;
        for(const source of [mid,a,b]){
            const strip=samples[source.index];
            if(!strip)continue;
            for(let k=0;k+3<strip.length;k+=4){
                if(k%512===0)yield;
                const station=strip[k],depth=strip[k+1],height=strip[k+3];
                if(depth<=0 || depth>maxRun || !(height>0))continue;
                const [i,j]=gridIndex([source.start[0]+station*source.along[0]+depth*source.inward[0],
                    source.start[1]+station*source.along[1]+depth*source.inward[1]]);
                const key=i+","+j, old=cells.get(key);
                if(seen.has(key) || old && (!old.inward || old.edge!==a.index && old.edge!==b.index))continue;
                const point=gridPoint(i,j);
                const offset=(e:typeof mid):MapPoint=>[point[0]-e.start[0],point[1]-e.start[1]];
                const d=dot(offset(mid),mid.inward), s=dot(offset(mid),mid.along), wing=Math.min(32,.7*d);
                if(d<=radius || d>=reach || s< -wing || s>mid.length+wing)continue;
                const da=dot(offset(a),a.inward),db=dot(offset(b),b.inward);
                if(Math.min(da,db)<=0 || !inSurvey(point) || !inside(outline,...point))continue;
                const heldHere=protection(i,j);
                if(heldHere.cutHeld || heldHere.blockers.length)continue;
                seen.add(key);
                const first=old?old.edge===a.index:s<mid.length/2;
                if((first?da:db)>maxRun)continue;
                // Keep the side grades straight away from the join. Fade only
                // the additional cut at the inner and lateral limits.
                const t=clamp(Math.min((reach-d)/20,(s+wing)/16,(mid.length+wing-s)/16));
                const fade=t*t*(3-2*t);
                const target=Math.max(0,softMin(d/4,softMin(da/left.ratio,db/right.ratio)));
                const prior=old?.units??0;
                const units=Math.round(prior+fade*Math.max(0,(height-target)*scale-prior));
                if(units>prior){
                    const cell:Cell={i,j,units,inward:true,edge:first?a.index:b.index,
                        corner:first?mid.index:b.index,isolatedEnd:first?"end":"start"};
                    cells.set(key,cell);
                    const weight=clamp((16-Math.min(s,mid.length-s))/12);
                    joinCuts.set(key,{cell,prior,level:height*scale,strip:source.index,weight});
                }
            }
        }
        // Round the return into unchanged or protected pixels before pricing it.
        // Never extend the footprint or undo an existing straight side cut.
        // The rim datum is local, so smooth the extra cut at its boundary and
        // only compare finished levels inside the same measured strip.
        const directions=[[1,0],[-1,0],[0,1],[0,-1]];
        for(let pass=0;pass<6;pass++){
            const next=new Map<Cell,number>();
            let visited=0;
            for(const {cell,prior,level,strip,weight} of joinCuts.values()){
                if(weight===0)continue;
                if(++visited%128===0)yield;
                const {i,j,units}=cell;
                let sum=0;
                for(const [x,z] of directions){
                    const near=joinCuts.get((i+x)+","+(j+z));
                    if(!near){sum+=prior;continue;}
                    const excess=near.cell.units-near.prior;
                    const target=near.strip===strip?near.cell.units+level-near.level:prior+excess;
                    sum+=Math.max(prior,Math.min(target,prior+excess+scale));
                }
                next.set(cell,Math.max(prior+1,Math.min(units,Math.round(units+.64*weight*(sum/4-units)))));
            }
            for(const [cell,value] of next)cell.units=value;
        }
        // The original side cut can be the high or low side of the seam.
        // Relax finished elevations across both cuts in the end returns only.
        // Compare neighbors in one survey strip, including fixed apron heights.
        const returns:{cell:Cell; band:Map<string,InwardSample>; level:number; max:number; blend:number}[]=[];
        for(const [key,cell] of cells){
            if(!cell.inward || (cell.edge!==a.index && cell.edge!==b.index))continue;
            const point=gridPoint(cell.i,cell.j);
            const delta:MapPoint=[point[0]-mid.start[0],point[1]-mid.start[1]];
            const d=dot(delta,mid.inward),s=dot(delta,mid.along);
            const side=Math.min(s,mid.length-s);
            if(d<=radius || d>=reach || side>=15 || side< -32)continue;
            const band=sections.get(cell.edge),sample=band?.get(key);
            if(!band || !sample || sample.straight && !joinCuts.has(key))continue;
            const blend=clamp((15-side)/10)*clamp((reach-d)/16)*clamp((32+side)/12);
            returns.push({cell,band,level:sample.height*scale,blend,
                max:Math.max(cell.units,Math.round(sample.height*scale))});
        }
        for(let pass=0;pass<10;pass++){
            yield;
            const changes=new Map<Cell,number>();
            for(const {cell,band,level,max,blend} of returns){
                let sum=0,count=0;
                for(const [x,z] of directions){
                    const key=(cell.i+x)+","+(cell.j+z),sample=band.get(key);
                    if(!sample)continue;
                    const other=cells.get(key);
                    sum+=level+Math.max(-scale,Math.min(scale,sample.height*scale-level))-(other?.inward?other.units:0);
                    count++;
                }
                if(count!==4)continue;
                const correction=level-cell.units-sum/count;
                changes.set(cell,Math.max(1,Math.min(max,Math.round(cell.units+.72*blend*correction))));
            }
            for(const [cell,units] of changes)cell.units=units;
        }
    }
    // The end envelope can deepen a cut again. Respect the gradual return
    // to the unchanged bank before tallying the waste for relocation.
    for(const [key,limit] of apronLimits){
        const c=cells.get(key);
        if(!c?.inward || !c.isolatedEnd)continue;
        if(limit===0)cells.delete(key);
        else c.units=Math.min(c.units,limit);
    }
    let unmeasuredExteriorCells = 0;
    const exteriorFinishes = new Map<number, CornerFinish>();
    const hybridCorners: { node: number; cut: number; outward: number; inward: number; required: number; finish: CornerFinish["status"] }[] = [];
    const unitVolume = cellArea / scale;
    // The wedge sits outside the edge strips. At a shared sample the bank owns
    // the height edit, so the fan can never charge or raise that pixel twice.
    for (const join of exteriorTerrain?.joins ?? []) {
        exteriorFinishes.set(join.node, {
            node: join.node, material: join.material, status: "as-is", surface: [], fence: join.fallbackFence ?? [],
        });
        let cut = 0;
        if (join.material === "waste")
            for (const cell of cells.values())
                if (cell.inward && cell.corner === join.node) cut += cell.units;
        if (!join.shape || join.status === "as-is" || join.needsDifferentSections || grid.cornerHeights[join.node] == null) {
            if (join.material === "waste")
                hybridCorners.push({ node: join.node, cut: cut * unitVolume, outward: 0,
                    inward: cut * unitVolume, required: 0, finish: "as-is" });
            continue;
        }
        const [x, z] = cornerSupports[join.node];
        const reach = Math.ceil(join.shape.limit / Math.min(...grid.step)) + 1;
        const previous = (join.node + edges.length - 1) % edges.length;
        const edge = review.pairs[join.node].first === "outward" ? previous : join.node;
        const sample = function* (shape: ExteriorCornerShape) {
            const fill = new Map<string, Cell>();
            let total = 0, missing = 0, blocked = false;
            for (let j = z - reach; j <= z + reach; j++) for (let i = x - reach; i <= x + reach; i++) {
                if ((i - x + reach) % 16 === 0) yield;
                const point = gridPoint(i, j), target = shape.sample(point);
                const key = `${i},${j}`;
                if (!target || inside(outline, ...point) || cells.has(key) || supports.has(key)) continue;
                const ground = protection(i, j);
                if (!inSurvey(point) || ground.blockers.length || ground.held) {
                    blocked = true;
                    continue;
                }
                const before = exteriorTerrain?.baselineHeight(i, j);
                if (before === undefined || !Number.isFinite(before)) {
                    missing++;
                    continue;
                }
                if (before - target.height > exteriorCutTolerance) {
                    blocked = true;
                    continue;
                }
                const support = Math.max(0, x - i, i - x - 1, z - j, j - z - 1);
                const units = Math.round(Math.max(0, target.height - before) * target.taper * clamp(support / supportBlendCells) * scale);
                if (units <= 0) continue;
                total += units;
                fill.set(key, { edge, i, j, corner: join.node, exterior: true, units, inward: false });
            }
            return { fill, total, missing, blocked };
        };
        const full = yield* sample(join.shape);
        unmeasuredExteriorCells += full.missing;
        const budget = join.material === "waste" ? cut : Infinity;
        const fits = (candidate: typeof full) => !candidate.blocked && candidate.missing === 0 && candidate.total <= budget;
        let factor = 1;
        let accepted = full;
        if (!fits(full)) {
            factor = 0;
            let high = 1;
            for (let pass = 0; pass < 9; pass++) {
                const middle = (factor + high) / 2;
                const shape = join.shape.shorten(middle);
                if (!shape) break;
                const measured = yield* sample(shape);
                if (fits(measured)) {
                    factor = middle;
                    accepted = measured;
                } else high = middle;
            }
        }
        const minRun = Math.max(...grid.step);
        const place = factor > 0 && join.runs.every(run => run * factor >= minRun);
        if (place) {
            for (const [key, cell] of accepted.fill) cells.set(key, cell);
            if (factor === 1) exteriorFinishes.set(join.node, join);
            else {
                const origin = outline[join.node];
                const fan = join.surface.slice(1).map(([x, z]): MapPoint =>
                    [origin[0] + factor * (x - origin[0]), origin[1] + factor * (z - origin[1])]);
                exteriorFinishes.set(join.node, { node: join.node, material: join.material, status: "shortened",
                    surface: [origin, ...fan], fence: [join.fence[0], ...fan, join.fence[join.fence.length - 1]] });
            }
        }
        if (join.material === "waste") {
            const outward = place ? accepted.total : 0;
            hybridCorners.push({ node: join.node, cut: cut * unitVolume, outward: outward * unitVolume,
                inward: (cut - outward) * unitVolume, required: full.total * unitVolume,
                finish: place ? factor < 1 ? "shortened" : join.status : "as-is" });
        }
    }
    const hasCornerEarthwork = (cell: Cell) => cell.corner !== undefined &&
        (cell.inward || review.purposes[cell.corner] === "earthwork");
    const placed = [...cells.values()];
    const importedTopsoil = new Map<number, number>();
    for (const cell of placed) {
        const join = cell.corner === undefined ? undefined : joins.get(cell.corner);
        if (cell.inward || (cell.exterior ? join?.material !== "dirt" : choices[cell.edge]?.treatment !== "outward")) continue;
        // Positive ids are edges, negative ids are the corner and its bank tie-ins.
        const finish = cell.corner === undefined ? undefined : exteriorFinishes.get(cell.corner);
        const location = finish?.material === "dirt" && finish.status !== "as-is"
            ? -(finish.node + 1) : cell.edge + 1;
        importedTopsoil.set(location, (importedTopsoil.get(location) ?? 0) + cell.units);
    }
    for (const edge of active) {
        if (choices[edge.index]?.treatment !== "hybrid") continue;
        const body = placed.filter(cell => cell.edge === edge.index && !cell.exterior);
        const cut = body.reduce((sum, cell) => sum + (cell.inward ? cell.units : 0), 0);
        const fill = body.reduce((sum, cell) => sum + (!cell.inward ? cell.units : 0), 0);
        if (cut <= 0 || !body.some(cell => !cell.inward && !cell.crestFill && cell.units > 0)) {
            blockers.add(`Edge ${edge.index + 1} needs a measured inside cut and outside fill for a hybrid grade.`);
        } else if (fill > cut) importedTopsoil.set(edge.index + 1, fill - cut);
    }
    const topsoil = [...importedTopsoil].sort(([a], [b]) => a - b)
        .map(([location, units]) => ({ location, volume: units * unitVolume }));
    const endCells = new Map<string, Cell[]>();
    for (const cell of placed) {
        if (!cell.isolatedEnd) continue;
        const key = cell.edge + "/" + cell.isolatedEnd;
        const group = endCells.get(key);
        if (group) group.push(cell);
        else endCells.set(key, [cell]);
    }
    // Subtotals of corner earthwork, never an extra charge to the waste budget.
    const isolatedEnds = Array.from(endCells.values(), group => ({
        edge: group[0].edge, side: group[0].isolatedEnd, node: group[0].corner,
        ...collectTotals(group, unitVolume)
    }));
    const totals = collectTotals(placed, unitVolume);
    const topsoilTotal = topsoil.reduce((total, line) => total + line.volume, 0);
    const wasteShoulder = Math.max(0, totals.shoulderFill - topsoilTotal);
    return {
        ...totals, isolatedEnds, unitVolume, topsoil, topsoilTotal, hybridCorners, exteriorFinishes,
        wasteShoulder, wasteSurplus: Math.max(0, totals.cut - wasteShoulder),
        corner: collectTotals(placed.filter(hasCornerEarthwork), unitVolume),
        body: collectTotals(placed.filter(cell => !hasCornerEarthwork(cell)), unitVolume),
        byCorner: edges.map(({ index }) => ({ purpose: review.purposes[index],
            ...collectTotals(placed.filter(cell => cell.corner === index), unitVolume) })),
        perEdge, heldCells: held.size, observedHeights, blockers: [...blockers], unmeasuredExteriorCells,
        pendingNodes: review.pendingNodes,
        changes: placed.map(cell => {
            const corner = hasCornerEarthwork(cell);
            return { x: cell.i, z: cell.j, edge: cell.edge,
                region: bends.has(cell.edge) ? 20 : cell.crestFill ? 13 : (corner ? 0 : 2) + (cell.inward ? 0 : 1), units: cell.inward ? -cell.units : cell.units,
                ...(cell.exterior ? { exteriorNode: cell.corner } : {}) };
        }),
    };
}
