import type { Choices } from "./landfill-conversion-diagram";

export type Point = readonly [number, number];
type Candidate = { id: string; point: Point; kind: "sapling" | "meadow" | "edge" | "fixture" };
type Trails = { paths: Point[][]; entrances: Point[]; approaches: Point[][]; pathWidth: number };
type FenceOpening = { edge: number; from: Point; to: Point };
export type Preview = Trails & { lights?:Point[]; surfaces:Point[][]; gaps:GateSite[]; oldRails:Point[][]; replacement:Point[][]; guards:Point[][]; sites:GateSite[]; outline: Point[]; width: number; height: number; candidates: Candidate[];
    area: number; clearings: Point[]; revision?: number; recorded: boolean; access: Point[][]; shoulders: Point[][]; conflicts: Point[][]; fence: Point[][]; openings: FenceOpening[] };

const cross = (a: Point, b: Point, c: Point) =>
    (b[0] - a[0]) * (c[1] - a[1]) - (b[1] - a[1]) * (c[0] - a[0]);
const between = (a: Point, b: Point, p: Point) =>
    p.every((v, axis) => v >= Math.min(a[axis], b[axis]) && v <= Math.max(a[axis], b[axis]));

function intersects(a: Point, b: Point, c: Point, d: Point) {
    const x = cross(a, b, c), y = cross(a, b, d), z = cross(c, d, a), w = cross(c, d, b);
    return (x * y < 0 && z * w < 0) || (x === 0 && between(a, b, c)) ||
        (y === 0 && between(a, b, d)) || (z === 0 && between(c, d, a)) ||
        (w === 0 && between(c, d, b));
}

function clearance(point: Point, ring: Point[]) {
    const [x, y] = point;
    let inside = false;
    let distance = Infinity;
    for (let i = 0; i < ring.length; i++) {
        const a = ring[i], b = ring[(i + 1) % ring.length];
        const dx = b[0] - a[0], dy = b[1] - a[1];
        if ((a[1] > y) !== (b[1] > y) && x < a[0] + dx * (y - a[1]) / dy) inside = !inside;
        const t = Math.max(0, Math.min(1, ((x - a[0]) * dx + (y - a[1]) * dy) / (dx * dx + dy * dy)));
        distance = Math.min(distance, Math.hypot(x - a[0] - t * dx, y - a[1] - t * dy));
    }
    return inside ? distance : -distance;
}

// A cell is safe only when its entire circumscribed disk fits inside the lot.
// Search the bounded grid for a continuous footprint, even on concave sites.
function trailFootprint(ring: Point[], width: number, height: number, margin: number, study?: ReturnType<typeof readStudy>) {
    const cell = Math.max(1, Math.max(width, height) / 40);
    const columns = Math.floor(width / cell);
    const runs = new Array<number>(columns).fill(0);
    let bestArea = 0;
    let best: { left: number; right: number; low: number; high: number } | undefined;
    for (let row = 0; row < Math.floor(height / cell); row++) {
        for (let col = 0; col < columns; col++) {
            const center: Point = [(col + 0.5) * cell, (row + 0.5) * cell];
            runs[col] = clearance(center, ring) >= cell * Math.SQRT1_2 + margin &&
                (!study || study.pad(center,cell*Math.SQRT1_2+margin,margin===2 ? 5 : 15)) ? runs[col] + 1 : 0;
            let rows = runs[col];
            for (let start = col; start >= 0 && rows > 0; start--) {
                rows = Math.min(rows, runs[start]);
                const span = col - start + 1;
                if (span * rows <= bestArea || Math.min(span, rows) * cell < 6 * margin) continue;
                bestArea = span * rows;
                best = { left: start * cell, right: (col + 1) * cell,
                    low: (row + 1 - rows) * cell, high: (row + 1) * cell };
            }
        }
    }
    return best;
}

function planTrails(ring: Point[], width: number, height: number, choices: Choices, study?: ReturnType<typeof readStudy>, north = false, selectedEdge = -1): Trails {
    const pathWidth = choices.access === 1 ? 4 : 2;
    const trails: Trails = { paths: [], entrances: [], approaches: [], pathWidth };
    const bounds = trailFootprint(ring, width, height, pathWidth / 2, study);
    if (!bounds) return trails;
    const { left, right, low, high } = bounds;
    const mid = (left + right) / 2;
    const bottom: Point = [mid, low], top: Point = [mid, high];
    if (choices.layout === 2) {
        // Follow three sides and leave the center open.
        trails.paths.push([[left, high], [left, low], bottom, [right, low], [right, high]]);
    } else {
        const cut = Math.min(right - left, high - low) / 5;
        trails.paths.push([bottom, [right - cut, low], [right, low + cut], [right, high - cut],
            [right - cut, high], top, [left + cut, high], [left, high - cut],
            [left, low + cut], [left + cut, low], bottom]);
        if (choices.layout === 1) trails.paths.push([bottom, top]);
    }

    // Stop at the first boundary crossing, including a re-entrant edge.
    function approach(anchor: Point, direction: number) {
        const [x, y] = anchor;
        let distance = Infinity;
        for (let i = 0; i < ring.length; i++) {
            const a = ring[i], b = ring[(i + 1) % ring.length];
            if ((a[0] > x) === (b[0] > x)) continue;
            const hit = a[1] + (x - a[0]) * (b[1] - a[1]) / (b[0] - a[0]);
            const delta = direction * (hit - y);
            if (delta > 0) distance = Math.min(distance, delta);
        }
        if (!Number.isFinite(distance)) return;
        const edge = normalGate(anchor, ring, direction, direction < 0 ? study?.foot ?? [] : []) ??
            [x, y + direction * distance] as Point;
        const gate = outerGate(anchor, edge, study?.rails ?? []);
        trails.entrances.push(gate);
        const connection = [anchor, gate];
        trails.approaches.push(connection);
        trails.paths.push(connection);
    }
    // The selected edge index follows the native grading outline, independent of
    // the canonical winding used for deterministic placement.
    if (selectedEdge >= 0 && choices.access !== 2) {
        const a = ring[selectedEdge], b = ring[(selectedEdge+1)%ring.length];
        if (!a || Math.hypot(a[0]-b[0],a[1]-b[1]) < pathWidth+2) return trails;
        const edge: Point = [(a[0]+b[0])/2,(a[1]+b[1])/2];
        let anchor: Point | undefined, best=Infinity;
        for (const path of trails.paths) for (let i=1; i<path.length; i++) {
            const [x,y]=path[i-1],dx=path[i][0]-x,dy=path[i][1]-y;
            const t=Math.max(0,Math.min(1,((edge[0]-x)*dx+(edge[1]-y)*dy)/(dx*dx+dy*dy)));
            const p: Point=[x+t*dx,y+t*dy];
            const dist=Math.hypot(p[0]-edge[0],p[1]-edge[1]);
            if (dist>=best || cross(a,b,p)<=0 || ring.some((q,j)=>j!==selectedEdge &&
                intersects(p,edge,q,ring[(j+1)%ring.length]))) continue;
            best=dist;
            anchor=p;
        }
        if (anchor) {
            const gate=outerGate(anchor,edge,study?.rails??[]);
            const line=[anchor,gate];
            trails.entrances.push(gate);
            trails.approaches.push(line);
            trails.paths.push(line);
        }
        return trails;
    }
    if (!north || choices.access === 2) approach(bottom, -1);
    if (north || choices.access === 2) approach(choices.layout === 2 ? [right, high] : top, 1);
    return trails;
}

// Clip every perimeter segment against each approach, including adjacent
// segments when a gate lands near a corner. Leave one metre clear per side.
export function selectFenceSpans(ring: Point[], approaches: Point[][], pathWidth: number, closed = true, exposed?:(p:Point,n:Point)=>boolean) {
    const runs: Point[][] = [];
    const openings: FenceOpening[] = [];
    const margin = pathWidth / 2 + 1;
    for (let i = 0; i < ring.length - (closed ? 0 : 1); i++) {
        const a = ring[i], b = ring[(i + 1) % ring.length];
        const dx = b[0] - a[0], dy = b[1] - a[1];
        if (!dx && !dy) continue;
        const at = (t: number): Point => [a[0] + dx * t, a[1] + dy * t];
        const gaps: [number, number][] = [];
        for (const [anchor, gate] of approaches) {
            if(exposed&&!exposed(projectTo(gate,a,b),[-dy,dx]))continue;
            const length = Math.hypot(gate[0] - anchor[0], gate[1] - anchor[1]);
            if (!length) continue;
            const ux = (gate[0] - anchor[0]) / length, uy = (gate[1] - anchor[1]) / length;
            const x = a[0] - anchor[0], y = a[1] - anchor[1];
            let start = 0, end = 1;
            function clip(origin: number, delta: number, low: number, high: number) {
                if (delta === 0) return origin >= low && origin <= high;
                const t0 = (low - origin) / delta, t1 = (high - origin) / delta;
                start = Math.max(start, Math.min(t0, t1));
                end = Math.min(end, Math.max(t0, t1));
                return start < end;
            }
            if (clip(x * ux + y * uy, dx * ux + dy * uy, -margin, length + margin) &&
                clip(y * ux - x * uy, dy * ux - dx * uy, -margin, margin)) gaps.push([start, end]);
        }
        let cursor = 0;
        for (const [start, end] of gaps.sort((a, b) => a[0] - b[0])) {
            if (start > cursor) runs.push([at(cursor), at(start)]);
            if (end > cursor) {
                const previous = openings[openings.length - 1];
                if (previous?.edge === i && start <= cursor) previous.to = at(end);
                else openings.push({ edge: i, from: at(start), to: at(end) });
            }
            cursor = Math.max(cursor, end);
        }
        if (cursor < 1) runs.push([at(cursor), b]);
    }
    return { fence: runs, openings };
}

function occupiesTrail([x, y]: Point, trails: Trails, setback = 2) {
    const buffer = trails.pathWidth / 2 + setback;
    for (const path of trails.paths) {
        for (let i = 1; i < path.length; i++) {
            const [ax, ay] = path[i - 1], [bx, by] = path[i];
            const dx = bx - ax, dy = by - ay;
            const t = Math.max(0, Math.min(1, ((x - ax) * dx + (y - ay) * dy) / (dx * dx + dy * dy)));
            if (Math.hypot(x - ax - t * dx, y - ay - t * dy) < buffer) return true;
        }
    }
    return false;
}

function outlineIndex(raw:Point[], ring:Point[], index:number, left:number, bottom:number) {
    if (index<0 || index>=ring.length) return -1;
    const same=(a:Point,b:Point)=>a[0]-left===b[0] && a[1]-bottom===b[1];
    const a=raw[index], b=raw[(index+1)%ring.length];
    return ring.findIndex((p,i)=>{
        const q=ring[(i+1)%ring.length];
        return (same(a,p)&&same(b,q)) || (same(a,q)&&same(b,p));
    });
}

// Use the finished rail, including returns on outward and hybrid extensions.
// The final approach determines which way the rail faces, regardless of winding.
export function faceOf(g:GateSite):Point {
    const p=g.route[g.route.length-2], [x,z]=g.normal;
    return p&&x*(g.at[0]-p[0])+z*(g.at[1]-p[1])<0?[-x,-z]:[x,z];
}
function similarity(a:GateSite,b:GateSite){
    const x=faceOf(a),y=faceOf(b);
    const dot=x[0]*y[0]+x[1]*y[1];
    return dot;
}
export function pairAllowed(a:GateSite,b:GateSite,custom=false){
    if(a.id===b.id)return false;
    const distance=gapDistance(a.at,b.at);
    return custom?distance>=40:distance>=60&&similarity(a,b)<Math.cos(Math.PI/4)-1e-6;
}
export function recommendFirst(sites:GateSite[]){
    const cost=(g:GateSite)=>g.distance/Math.max(1,gapDistance(g.route[0],g.at))+g.grade/100+g.distance/2000;
    return sites.filter(g=>g.route.length>1).sort((a,b)=>cost(a)-cost(b)||(a.id<b.id?-1:1))[0];
}
export function recommendSecond(first:GateSite,sites:GateSite[]){
    const score=(b:GateSite)=>2*(1-similarity(first,b))+
        Math.min(200,gapDistance(first.at,b.at))/100+(first.edge!==b.edge ? .5:0)
        -b.grade/15-b.distance/500;
    return sites.filter(g=>g.route.length>1&&pairAllowed(first,g))
        .sort((a,b)=>score(b)-score(a)||(a.id<b.id?-1:1))[0];
}

export function planMeadow(raw: Point[], choices: Choices, snapshot?: Study, reserve?: Reserve, north = false, trees = 26, selectedEdge = -1, chosen?:string[], wide=false, scanned?:GateSite[],uses:Record<string,number>={},customPair=false): Preview | undefined {
    if (raw.length < 3 || raw.length > 257 || raw.some(p => p.some(v => !Number.isFinite(v)))) return;
    const ring = raw.slice();
    if (ring.length > 3 && ring[0].every((v, i) => v === ring[ring.length - 1][i])) ring.pop();
    const left = Math.min(...ring.map(p => p[0]));
    const bottom = Math.min(...ring.map(p => p[1]));
    const outline: Point[] = ring.map(([x, y]) => [x - left, y - bottom]);
    const width = Math.max(...outline.map(p => p[0]));
    const height = Math.max(...outline.map(p => p[1]));
    if (!(width > 0 && height > 0 && Number.isFinite(width + height))) return;
    let area = 0;
    for (let i = 0; i < outline.length; i++) {
        const a = outline[i], b = outline[(i + 1) % outline.length];
        if (a[0] === b[0] && a[1] === b[1]) return;
        area += a[0] * b[1] - a[1] * b[0];
        const previous = outline[(i + outline.length - 1) % outline.length];
        if (cross(previous, a, b) === 0 && (between(previous, a, b) || between(a, b, previous))) return;
        for (let j = i + 2; j < outline.length; j++) {
            if (i === 0 && j === outline.length - 1) continue;
            if (intersects(a, b, outline[j], outline[(j + 1) % outline.length])) return;
        }
    }
    if (Math.abs(area) < 1) return;
    if (area < 0) outline.reverse();
    const first = outline.reduce((best, p, i) =>
        p[0] < outline[best][0] || (p[0] === outline[best][0] && p[1] < outline[best][1]) ? i : best, 0);
    const normalized = outline.slice(first).concat(outline.slice(0, first));
    const candidates: Candidate[] = [];
    const study = snapshot && readStudy(snapshot, left, bottom);
    const areaM2 = Math.abs(area)/2;
    const selected = outlineIndex(raw, normalized, selectedEdge, left, bottom);
    const config = {...choices, access:wide?1:choices.access};
    const trails = planTrails(normalized, width, height, config, study, north, selected);
    let sites:GateSite[]=[];
    const gaps:GateSite[]=[];
    const exposed=study?perimeterCheck(normalized,study):undefined;
    if(chosen){
        trails.paths=trails.paths.filter(p=>!trails.approaches.includes(p));
        trails.entrances=[];trails.approaches=[];
        if(study)sites=scanned??finishSurvey(gateSurvey(ring.map(([x,y])=>[x-left,y-bottom]),trails,study));
        let trunk:Point[]|undefined;
        for(const id of chosen){
            const gate=sites.find(g=>g.id===id);
            if(!gate||!exposed?.(gate.at,gate.normal)||gaps.some(g=>!pairAllowed(g,gate,customPair)))continue;
            gaps.push(gate);
            if(uses[id]===0||!gate.route.length)continue;
            // Snap the interior end to the specific path layout, even after a layout edit.
            const route=trunk&&gate.join?gate.join(trunk):gate.fair?.()??gate.route.slice();
            if(!route)continue;
            if(!trunk)trunk=route;
            const start=route[0];
            let anchor=start, distance=Infinity;
            for(const path of trails.paths) for(let i=1;i<path.length;i++){
                const a=projectTo(start,path[i-1],path[i]),d=gapDistance(start,a);
                if(d<distance){anchor=a;distance=d;}
            }
            if(!Number.isFinite(distance)||!study)continue;
            let blocked=false;
            for(let j=0;j<distance;j++){
                const x=anchor[0]+(start[0]-anchor[0])*j/distance,z=anchor[1]+(start[1]-anchor[1])*j/distance;
                if(!study.pad([x,z],trails.pathWidth/2,wide?5:15)){blocked=true;break;}
            }
            if(blocked)continue;
            if(distance>.001)route.unshift(anchor);
            trails.paths.push(route);
            trails.entrances.push(gate.at);
            trails.approaches.push(gate.route.slice(-2));
        }
    }
    const access = study?.access ?? [], shoulders = study?.shoulders ?? [];
    const conflicts: Point[][] = [];
    if (study) for (const path of trails.paths.filter(p=>!chosen||!trails.entrances.includes(p[p.length-1]))) for (let i=1; i<path.length; i++) {
        const [x,y] = path[i-1], dx = path[i][0]-x, dy = path[i][1]-y;
        const steps = Math.min(4096, Math.max(1,Math.ceil(Math.hypot(dx,dy))));
        let start = -1;
        const at = (j: number): Point => [x+dx*j/steps, y+dy*j/steps];
        for (let j=0; j<=steps; j++) {
            const unsafe = !study.pad(at(j),trails.pathWidth/2,trails.pathWidth===4 ? 5 : 15);
            if (unsafe && start<0) start = Math.max(0,j-1);
            if (start>=0 && (!unsafe || j===steps)) {
                conflicts.push([at(start),at(j)]);
                start = -1;
            }
        }
    }
    // Greenway Park recipe, adapted from Placemaker GreenwayParkLayer in
    // Core/Layers/Leisure/ExtraLeisureLayers.cs (51b39d1, GPL-3.0).
    // Carry the planting interval across corners. Reserve future trail and gate space
    // before showing the first sapling. Ignore entrance spurs for avenue planting.
    const forest = reserve && reservePlants(normalized,width,height,areaM2,trails,study,reserve);
    if (!forest) {
        const saplings: Point[] = [];
        const nearTree = (p: Point, gap: number) => saplings.some(q => Math.hypot(p[0]-q[0],p[1]-q[1]) < gap);
        let plantingSeed=0x45ad953;
        const scatter=()=>((plantingSeed=(Math.imul(plantingSeed,1664525)+1013904223)>>>0)/4294967296);
        const avenueSpacing = Math.max(16*Math.sqrt(26/Math.max(trees,1)), Math.max(width,height)/56);
        const target = Math.round(areaM2*trees/10000);
        for (const path of trails.paths) {
            if (trails.approaches.includes(path)) continue;
            let next = avenueSpacing/2;
            for (let i=1; i<path.length; i++) {
                const [x,z] = path[i-1], dx = path[i][0]-x, dz = path[i][1]-z;
                const length = Math.hypot(dx,dz);
                if (length < .001) continue;
                for (; next<=length; next+=avenueSpacing*(.48+.73*scatter())) {
                    for (const side of [-1,1]) {
                        if(scatter()<.16)continue;
                        const along=Math.min(length,Math.max(0,next+(scatter()-.5)*avenueSpacing*.85));
                        const offset = side*(trails.pathWidth/2+2.8+scatter()*10);
                        const p: Point = [x+(along*dx-offset*dz)/length,z+(along*dz+offset*dx)/length];
                        if (saplings.length>=target || clearance(p,normalized)<2.4 || nearTree(p,4.8) || occupiesTrail(p,trails) ||
                            trails.entrances.some(g=>Math.hypot(p[0]-g[0],p[1]-g[1])<10) ||
                            (study && !study.suitable(p))) continue;
                        candidates.push({id:"sapling-"+saplings.length,point:p,kind:"sapling"});
                        saplings.push(p);
                    }
                }
                next -= length;
            }
        }
        const fixtureLimit = [2, 3, 0][choices.features];
        const spacing = Math.max([8, 11, 14][choices.ground], Math.max(width, height) / 32);
        let fixtures = 0;
        for (let row = 0; (row + 0.5) * spacing < height; row++) {
            for (let col = 0; (col + 0.5) * spacing < width; col++) {
                const hash = (Math.imul(row + 1, 73856093) ^ Math.imul(col + 1, 19349663)) >>> 0;
                const x = (col + .12 + scatter()*.76) * spacing;
                const y = (row + .12 + scatter()*.76) * spacing;
                const point: Point = [x, y];
                const edge = clearance(point, normalized);
                if (edge < 2 || x > width || y > height) continue;
                const planting = choices.perimeter > 0 && edge < choices.perimeter * 5 + 2;
                if (nearTree(point,2.4) || (study && !study.suitable(point,35)) || occupiesTrail(point, trails)) continue;
                candidates.push({ id: `plant-${row}-${col}`, point, kind: planting ? "edge" : "meadow" });
                const fixture: Point = [x + 2, y];
                const radius = choices.features===0 ? 4 : 1.5;
                if (!planting && fixtures < fixtureLimit && edge < 14 && trails.paths.length &&
                    !nearTree(fixture,radius+2.4) && (!study || study.pad(fixture,radius)) &&
                    clearance(fixture,normalized)>=Math.max(2,radius) && !occupiesTrail(fixture,trails,radius) &&
                    !candidates.some(c=>c.kind==="fixture" && Math.hypot(c.point[0]-fixture[0],c.point[1]-fixture[1])<radius*2)) {
                    candidates.push({ id: `fixture-${row}-${col}`, point: fixture, kind: "fixture" });
                    fixtures++;
                }
            }
        }
    }
    // Clip the selected rail openings independently of trail connectivity.
    // A short perpendicular axis defines the width even when no route exists.
    // Plant only on measured graded extensions, never extrapolate the old boundary.
    if(study && study.surfaces.length && chosen){
        const out=forest?forest.candidates:candidates;
        const [sx,,sz,ox,oz]=study.grid;
        const walk={...trails,paths:study.rails.concat(study.access)};
        const apron=study.levels.filter(c=>!c[3]).map(c=>({
            pos:[c[0]/sx-ox-left,c[1]/sz-oz-bottom] as Point,
            hash:(Math.imul(c[0],73856093)^Math.imul(c[1],19349663))>>>0
        })).filter(({pos})=>clearance(pos,normalized)<0&&study.surfaces.some(poly=>clearance(pos,poly)>2.5));
        const area=apron.length/(sx*sz);
        let nt=Math.min(900-out.filter(c=>c.kind==="sapling").length,Math.round(area*(reserve?reserve.trees:trees)/10000));
        let nb=Math.min(600-out.filter(c=>c.kind==="edge"||c.kind==="meadow").length,Math.round(area*(reserve?reserve.bushes:100)/10000));
        for(const {pos:base,hash} of apron.sort((a,b)=>a.hash-b.hash)){
            if(nt<=0&&nb<=0)break;
            const mix=(v:number)=>((Math.imul(v^(v>>>16),0x9e3779b1)>>>0)/4294967296-.5);
            const pos:Point=[base[0]+mix(hash)*.92/sx,base[1]+mix(hash^0xa7732)*.92/sz];
            if(clearance(pos,normalized)>=0||!study.surfaces.some(poly=>clearance(pos,poly)>2.5))continue;
            const tree=nt>0&&study.suitable(pos,25);
            if(!tree&&(nb<=0||!study.suitable(pos,35)))continue;
            if(occupiesTrail(pos,trails,2.5)||occupiesTrail(pos,walk,2.5)||gaps.some(g=>gapDistance(pos,g.at)<9)||
              out.some(c=>gapDistance(pos,c.point)<(c.kind==="fixture"?7:tree?5:3)))continue;
            out.push({id:"bank-"+hash+"-"+pos.join("-"),kind:tree?"sapling":"edge",point:pos});
            if(tree)nt--;else nb--;
        }
    }
    const axes=chosen?gaps.map(g=>[[g.at[0]+g.normal[0]*.1,g.at[1]+g.normal[1]*.1] as Point,g.at]):trails.approaches;
    const perimeter = { oldRails:[] as Point[][],replacement:[] as Point[][],guards:[] as Point[][],fence: [] as Point[][], openings: [] as FenceOpening[] };
    const recorded = !!study?.rails.length;
    // Never close an open recorded curve or bridge two separate sections.
    for (const line of recorded ? study!.rails : [normalized]) {
        const part = selectFenceSpans(line, study?.guards.has(line)?[]:axes, trails.pathWidth, !recorded,chosen?exposed:undefined);
        if(study?.guards.has(line))perimeter.guards.push(line);else if(recorded){perimeter.oldRails.push(line);perimeter.replacement.push(...part.fence);}
        perimeter.fence.push(...part.fence);
        perimeter.openings.push(...part.openings);
    }
    return { surfaces:study?.surfaces??[], gaps, sites, outline: normalized, area: areaM2, clearings: forest?.clearings ?? [], width, height, candidates: forest?.candidates ?? candidates, access, shoulders, conflicts, revision: study?.revision, recorded, ...perimeter, ...trails };
}


// Independent TS implementation informed by Placemaker 51b39d1, Common/GateApproach.Route
// and Common/Fences.Runs (ParkManager ancestry). No game network emission.
// [revision, scale and offset, recorded path points, conversion pixels]
export type Study = [number, number[], number[][], number[][], string?];
export function readStudy([revision, grid, records, levels]: Study, left: number, bottom: number) {
    const [sx, sy, sz, ox, oz] = grid;
    if (!grid.every(Number.isFinite) || !(sx > 0 && sy > 0 && sz > 0)) throw Error("Grid");
    const cells = new Map<string, number[]>();
    for (const cell of levels) cells.set(cell[0] + ":" + cell[1], cell);
    if (cells.size !== levels.length || !cells.size) throw Error("Heightmap");
    // ParkHeightmap eight-neighbour stencil. Preview assumptions only: 5% pads and wide paths,
    // 15% walking trails, 25% trees, 35% low planting. No global height or level summit requirement.
    function suitable([x, z]: Point, grade = 25) {
        const u = Math.round((x + left + ox) * sx), v = Math.round((z + bottom + oz) * sz);
        const p = cells.get(u + ":" + v);
        if (!p || p[3] !== 0) return false;
        for (let i = -1; i <= 1; i++) for (let j = -1; j <= 1; j++) {
            const q = cells.get((u + i) + ":" + (v + j));
            if (!q || q[3] !== 0 || Math.abs(q[2] - p[2]) * 100 > grade * sy * Math.hypot(i / sx, j / sz)) return false;
        }
        return true;
    }
    // Check every terrain square touched by the proposed disk, including the
    // outer rim. A center sample on a narrow ridge cannot establish a pad.
    const eligibility = new Map<string,boolean>();
    function pad([x,z]:Point,r:number,grade=5) {
        const u=(x+left+ox)*sx, v=(z+bottom+oz)*sz;
        if ((2*r*sx+1)*(2*r*sz+1)>cells.size*4) return false;
        for (let i=Math.ceil(u-r*sx-.5);i<=Math.floor(u+r*sx+.5);i++)
            for (let j=Math.ceil(v-r*sz-.5);j<=Math.floor(v+r*sz+.5);j++) {
                if (Math.hypot(Math.max(0,Math.abs(u-i)-.5)/sx,Math.max(0,Math.abs(v-j)-.5)/sz)>r) continue;
                const key=grade+":"+i+":"+j;
                if (!eligibility.has(key)) eligibility.set(key,suitable([i/sx-left-ox,j/sz-bottom-oz],grade));
                if (!eligibility.get(key)) return false;
            }
        return true;
    }
    const rails: Point[][] = [], access: Point[][] = [], shoulders: Point[][] = [], foot: Point[] = [];
    const guards = new Set<Point[]>();
    const surfaces:Point[][]=[];
    const installed=records.some(([kind])=>kind===11||kind===6);
    const late = records.some(([k]) => k === 11 || k === 12 || k === 10);
    for (let i = 0; i < records.length;) {
        const [kind, piece] = records[i];
        const points: Point[] = [];
        while (i < records.length && records[i][0] === kind && records[i][1] === piece) {
            const [,, x, z] = records[i++];
            points.push([x - left, z - bottom]);
        }
        if (kind === 10) shoulders.push(points);
        if ((kind===1||kind===2||kind===10)&&points.length>=3) surfaces.push(points);
        if (kind === 4 && points.length > 2) access.push([...points, points[0]]);
        if (kind < 5 || kind === 10 || kind > 12 || (late && kind <= 6)) continue;
        if (points.length !== 4) throw Error("Incomplete recorded curve");
        const [a,b,c,d] = points;
        const line: Point[] = [];
        const distance = (p: Point, q: Point) => Math.hypot(p[0]-q[0], p[1]-q[1]);
        const n = Math.min(128, Math.max(4, Math.ceil((distance(a,b)+distance(b,c)+distance(c,d))/2)));
        for (let j = 0; j <= n; j++) {
            const t = j/n, u = 1-t;
            const value = (k: number) => u*u*u*a[k]+3*u*u*t*b[k]+3*u*t*t*c[k]+t*t*t*d[k];
            line.push([value(0),value(1)]);
        }
        if(kind===12)guards.add(line);
        if (kind === 9) foot.push(a,d);
        if (kind >= 7 && kind <= 9) access.push(line);
        else rails.push(line);
    }
    const elevation = ([x,z]: Point) => cells.get(Math.round((x+left+ox)*sx)+":"+Math.round((z+bottom+oz)*sz))?.[2] ?? -Infinity;
    return { grid, levels, left, bottom, guards, surfaces, installed, revision, suitable, pad, elevation, rails, access, shoulders, foot };
}

// The normal foot gives a square approach. Reject shortcuts across concavities.
// Prefer a recorded pedestrian endpoint for the first entrance when available.
function normalGate(anchor: Point, ring: Point[], direction: number, foot: Point[]): Point | undefined {
    let best = Infinity, selected: Point | undefined;
    for (let i = 0; i < ring.length; i++) {
        const a = ring[i], b = ring[(i+1)%ring.length];
        const dx = b[0]-a[0], dz = b[1]-a[1];
        const t = ((anchor[0]-a[0])*dx + (anchor[1]-a[1])*dz)/(dx*dx+dz*dz);
        if (t < 0 || t > 1) continue;
        const p: Point = [a[0]+dx*t, a[1]+dz*t];
        if ((p[1]-anchor[1])*direction <= 0 || cross(a,b,anchor) <= 0) continue;
        const cost = Math.hypot(p[0]-anchor[0],p[1]-anchor[1]) +
            (foot.length ? foot.reduce((r,q)=>Math.min(r,Math.hypot(p[0]-q[0],p[1]-q[1])), Infinity) : 0);
        if (cost >= best || ring.some((q,j)=>j!==i && intersects(anchor,p,q,ring[(j+1)%ring.length]))) continue;
        best = cost;
        selected = p;
    }
    return selected;
}

// A late outward fence may sit beyond the native edge. Continue a short straight
// approach only as far as the first intersecting recorded panel.
function outerGate(a: Point, gate: Point, rails: Point[][]): Point {
    const dx = gate[0]-a[0], dy = gate[1]-a[1];
    let limit = 30;
    let end = gate;
    for (const line of rails) for (let i=1; i<line.length; i++) {
        const p = line[i-1], q = line[i];
        const x = q[0]-p[0], y = q[1]-p[1], det = dx*y-dy*x;
        if (Math.abs(det)<1e-9) continue;
        const t = ((p[0]-gate[0])*y-(p[1]-gate[1])*x)/det;
        const u = ((p[0]-gate[0])*dy-(p[1]-gate[1])*dx)/det;
        const distance = t*Math.hypot(dx,dy);
        if (u<0 || u>1 || distance<0 || distance>limit) continue;
        limit = distance;
        end = [gate[0]+dx*t,gate[1]+dy*t];
    }
    return end;
}


// Placemaker Recipes/natureReserve.json → NatureReserveLayer.DefinePresets,
// DefineControls and PlanCore. Density is a target per hectare, never a quota
// that overrides protected cells. This renderer budgets symbols separately.
export type Reserve = { trees: number; bushes: number; clearings: number; lookout: boolean; side?: "high"|"west"|"east" };
export const reservePresets: Record<string, Reserve> = {
    Forest: { trees:260, bushes:120, clearings:2, lookout:true },
    Heath: { trees:20, bushes:340, clearings:3, lookout:true },
    Wildwood: { trees:380, bushes:200, clearings:1, lookout:false }
};

function reservePlants(ring: Point[], width: number, height: number, area: number, trails: Trails,
    study: ReturnType<typeof readStudy> | undefined, options: Reserve) {
    const candidates: Candidate[] = [];
    const clearings: Point[] = [];
    let seed = 0xC1E0;
    const random = () => ((seed = (Math.imul(seed,1664525)+1013904223)>>>0) / 4294967296);
    const distance = (a: Point,b: Point) => Math.hypot(a[0]-b[0],a[1]-b[1]);
    const valid = (p: Point, radius: number) => (!study || (radius>=4 ? study.pad(p,radius) : study.suitable(p,radius<2?35:25))) &&
        clearance(p,ring)>=radius && !occupiesTrail(p,trails,radius) &&
        trails.entrances.every(g=>distance(g,p)>radius+3);
    // Sample both sides of the trail. Keep the highest eligible recorded lookout.
    const anchors: Point[] = [];
    for (const path of trails.paths) for (let i=1; i<path.length; i++) {
        const [x,z]=path[i-1], dx=path[i][0]-x, dz=path[i][1]-z;
        const len=Math.hypot(dx,dz);
        for(let d=7; d<len && anchors.length<1200; d+=Math.max(8,len/60)) {
            for(const offset of [12,-12,6,-6])
                anchors.push([x+(dx*d-dz*offset)/len,z+(dz*d+dx*offset)/len]);
        }
    }
    if (options.lookout && study) {
        const high = anchors.filter(p=>valid(p,4) && (options.side==="west" ? p[0]<width/2 : options.side==="east" ? p[0]>=width/2 : true)).sort((a,b)=>study.elevation(b)-study.elevation(a))[0];
        if (high) {
            candidates.push({id:"lookout",point:high,kind:"fixture"});
            // A perpendicular spur can join an existing straight segment. Network splits it at the shared point.
            // Stay off entrance approaches and outside the shelter's five-metre protected footprint.
            let join:Point|undefined, nearest=15;
            for(const line of trails.paths) for(let i=1;i<line.length;i++){
                const a=line[i-1],b=line[i],dx=b[0]-a[0],dz=b[1]-a[1],len=distance(a,b);
                if(len<12)continue;
                const t=Math.max(0,Math.min(1,((high[0]-a[0])*dx+(high[1]-a[1])*dz)/(len*len)));
                const foot:Point=[a[0]+dx*t,a[1]+dz*t],d=distance(high,foot);
                if(d>=nearest)continue;
                nearest=d;
                join=t*len>=6&&(1-t)*len>=6&&!trails.approaches.includes(line)?foot:undefined;
            }
            if(join&&nearest>=11&&trails.pathWidth===2){
                const start=join;
                const at=(d:number):Point=>[start[0]+(high[0]-start[0])*d/nearest,start[1]+(high[1]-start[1])*d/nearest];
                const end=nearest-5.5;
                let clear=true;
                for(let j=0;j<=Math.ceil(end);j++){
                    const d=end*j/Math.ceil(end),p=at(d);
                    if(clearance(p,ring)<3||!study.pad(p,2,5)||trails.entrances.some(g=>distance(p,g)<10)||
                       (d>3.1&&occupiesTrail(p,trails,2))){clear=false;break;}
                }
                if(clear)trails.paths.push([start,at(end)]);
            }
        }
    }
    for (const p of anchors) {
        if (clearings.length>=options.clearings) break;
        if (!valid(p,9) || clearings.some(q=>distance(p,q)<27) || candidates.some(q=>distance(p,q.point)<14)) continue;
        clearings.push(p);
        candidates.push({id:"bench-"+clearings.length,point:p,kind:"fixture"});
    }
    const occupied = new Map<string,Point[]>();
    function plant(kind: "sapling"|"edge", density: number, limit: number) {
        const count=Math.min(limit,Math.floor(density*area/10000));
        let center: Point = [0,0], placed=0;
        for (let i=0; i<count*6 && placed<count; i++) {
            const grove=kind==="sapling"&&density>=180;
            const spread=grove?(density>=340?15:18):26;
            if(i%(grove?12:8)===0) center=[width*random(),height*random()];
            const p: Point=[center[0]+(random()-.5)*spread,center[1]+(random()-.5)*spread];
            if (p[0]<0 || p[1]<0 || p[0]>width || p[1]>height || !valid(p,kind==="sapling"?2.2:1.2) ||
                clearings.some(q=>distance(q,p)<9) || candidates[0]?.id==="lookout" && distance(candidates[0].point,p)<5) continue;
            const x=Math.floor(p[0]/5), y=Math.floor(p[1]/5);
            let taken=false;
            for(let a=x-1;a<=x+1;a++) for(let b=y-1;b<=y+1;b++)
                if(occupied.get(a+":"+b)?.some(q=>distance(q,p)<(kind==="sapling"?(grove?3.8:4.4):2.5))) taken=true;
            if(taken) continue;
            const key=x+":"+y;
            if(!occupied.has(key)) occupied.set(key,[]);
            occupied.get(key)!.push(p);
            candidates.push({id:kind+"-"+placed++,point:p,kind});
        }
    }
    plant("sapling",options.trees,900);
    plant("edge",options.bushes,600);
    return {candidates,clearings};
}

// Read a prefix of the frozen design. Never call an emitter, join separate
// courses or regenerate a layout while the preview clock is running.
function prefix(lines: Point[][], fraction: number) {
    if (fraction>=1) return lines;
    if (fraction<=0) return [];
    const length = (a:Point,b:Point) => Math.hypot(a[0]-b[0],a[1]-b[1]);
    let total = 0;
    for (const line of lines) for(let i=1;i<line.length;i++) total+=length(line[i-1],line[i]);
    let left=total*fraction;
    const result:Point[][]=[];
    for(const line of lines) {
        if(left<=0) break;
        const run=[line[0]];
        for(let i=1;i<line.length && left>0;i++) {
            const a=line[i-1], b=line[i], size=length(a,b);
            if(size<=left) run.push(b);
            else run.push([a[0]+(b[0]-a[0])*left/size,a[1]+(b[1]-a[1])*left/size]);
            left-=size;
        }
        if(run.length>1) result.push(run);
    }
    return result;
}

export const phaseTicks = 60;
export function previewFrame(plan:Preview, tick:number) {
    const progress = (phase:number) => Math.min(1,Math.max(0,tick/phaseTicks-phase));
    const trees = plan.candidates.filter(c=>c.kind==="sapling");
    const finishing = plan.candidates.filter(c=>c.kind!=="sapling");
    return {
        candidates: trees.slice(0,Math.floor(trees.length*progress(0)))
            .concat(finishing.slice(0,Math.floor(finishing.length*progress(3)))),
        paths: prefix(plan.paths,progress(1)),
        entrances: progress(1)===1 ? plan.entrances : [],
        fence: prefix(plan.fence,progress(2)),
        conflicts: progress(1)===1 ? plan.conflicts : []
    };
}

export type GateSite = { fair?:()=>Point[]; join?:(other:Point[])=>Point[]|undefined; detour?:boolean; normal:Point; id:string; edge:number; at:Point; grade:number; route:Point[]; distance:number };
type Survey = ReturnType<typeof readStudy>;
const gapDistance = (a:Point,b:Point)=>Math.hypot(a[0]-b[0],a[1]-b[1]);
function projectTo(p:Point,a:Point,b:Point):Point {
    const x=b[0]-a[0],z=b[1]-a[1];
    const t=Math.max(0,Math.min(1,((p[0]-a[0])*x+(p[1]-a[1])*z)/(x*x+z*z||1)));
    return [a[0]+x*t,a[1]+z*t];
}

// Flood outwards from trail samples over a grade-limited grid. A gate must
// terminate on a measured rail. Only the site's own fence can be crossed at
// the last approach. Water, driveways, utilities and missing cells stay closed.
function finishSurvey(scan:Generator<number,GateSite[]>) {
    let step=scan.next();
    while(!step.done)step=scan.next();
    return step.value;
}
export type GateCheck={visited?:number;byEdge?:{total:number;clear:number;near:boolean}[];samples:number;local:number;reached:number};
export function* scanPark(raw:Point[],snapshot:Study,wide:boolean,check?:GateCheck,fast=false):Generator<number,GateSite[]> {
    const left=Math.min(...raw.map(p=>p[0])),bottom=Math.min(...raw.map(p=>p[1]));
    const native:Point[]=raw.map(([x,y])=>[x-left,y-bottom]);
    if(distinctEnd(native)) native.pop();
    if(check)check.byEdge=native.map(()=>({total:0,clear:0,near:false}));
    const survey=readStudy(snapshot,left,bottom);
    yield 5;
    const width=Math.max(...native.map(p=>p[0])),height=Math.max(...native.map(p=>p[1]));
    const trails=planTrails(native,width,height,{layout:0,access:wide?1:0,ground:0,features:2,perimeter:0},survey);
    trails.paths=trails.paths.filter(p=>!trails.approaches.includes(p));
    yield 15;
    return yield* gateSurvey(native,trails,survey,check,fast);
}
function distinctEnd(ring:Point[]){return ring.length>3 && gapDistance(ring[0],ring[ring.length-1])===0;}
// A public opening must cross the outside of the finished footprint.
// Include the grading surfaces and later covers, so a buried original edge
// cannot act as an exit. Probe both sides to handle either winding.
function perimeterCheck(native:Point[],study:Pick<Survey,"surfaces">,orient=false){
    const rings=[native,...study.surfaces];
    function inside(x:number,y:number){
        return rings.some(poly=>{
            let hit=false;
            for(let i=0,j=poly.length-1;i<poly.length;j=i++){
                const a=poly[j],b=poly[i];
                if((a[1]>y)!==(b[1]>y)&&x<a[0]+(y-a[1])*(b[0]-a[0])/(b[1]-a[1]))hit=!hit;
            }
            return hit;
        });
    }
    return ([x,y]:Point,[nx,ny]:Point)=>{
        const length=Math.hypot(nx,ny);
        if(!Number.isFinite(length)||length<.001)return false;
        const dx=.15*nx/length,dy=.15*ny/length;
        if(orient)return inside(x+dx,y+dy);
        return inside(x+dx,y+dy)!==inside(x-dx,y-dy);
    };
}
function* gateSurvey(native:Point[], trails:Trails, study:Survey,check?:GateCheck,fast=false):Generator<number,GateSite[]> {
    const perimeter=perimeterCheck(native,study),pointsIn=perimeterCheck(native,study,true);
    const {grid,levels,left,bottom,rails,guards}=study;
    if (!rails.length) return [];
    const [sx,sy,sz,ox,oz]=grid;
    const limit=trails.pathWidth===4?5:15;
    const radius=trails.pathWidth/2;
    const world=(x:number,z:number):Point=>[x/sx-left-ox,z/sz-bottom-oz];
    const pixel=(p:Point):Point=>[Math.round((p[0]+left+ox)*sx),Math.round((p[1]+bottom+oz)*sz)];
    const key=(x:number,z:number)=>x*262144+z;
    const cells=new Map(levels.map(c=>[key(c[0],c[1]),c]));
    const pos=(c:number[])=>world(c[0],c[1]);
    const at=(p:Point)=>cells.get(key(...pixel(p)));
    const nearRail=new Set<number[]>();
    const nearGuard=new Set<number[]>();
    for(const line of rails) for(const p of line) {
        const [x,z]=pixel(p);
        for(let i=-1;i<=1;i++) for(let j=-1;j<=1;j++){
            const c=cells.get(key(x+i,z+j));
            if(!c)continue;
            if(guards.has(line)) nearGuard.add(c);
            if(!i&&!j)nearRail.add(c);
        }
    }
    // A recorded SiteFence mask can outlive the original boundary after grading.
    // Only bridge a former edge enclosed by the finished footprint. Live rails,
    // guards, access and all composite restrictions still block the route.
    const retired=new Set<number[]>();
    if(study.installed&&study.surfaces.length){
        for(const cell of levels){
            if(cell[3]!==512||nearRail.has(cell)||nearGuard.has(cell))continue;
            const p=pos(cell);
            for(let i=0;i<native.length;i++){
                const a=native[i],b=native[(i+1)%native.length],q=projectTo(p,a,b);
                if(gapDistance(p,q)>Math.hypot(1/sx,1/sz))continue;
                const dx=b[0]-a[0],dz=b[1]-a[1],len=Math.hypot(dx,dz);
                if(!len)continue;
                const covered=[-1,1].every(sign=>{
                    const t=sign*1.5/len;
                    const probe:Point=[q[0]-dz*t,q[1]+dx*t];
                    return clearance(probe,native)>0||study.surfaces.some(r=>clearance(probe,r)>0);
                });
                if(covered){retired.add(cell);break;}
            }
        }
    }
    const available=(c:number[]|undefined,gate=false):c is number[]=>!!c && !nearGuard.has(c) &&
        (gate ? (c[3]&~(1<<9))===0 : (!c[3]||retired.has(c))&&!nearRail.has(c));
    const slope=(a:number[],b:number[])=>100*Math.abs(a[2]-b[2])/sy/
        Math.max(.001,Math.hypot((a[0]-b[0])/sx,(a[1]-b[1])/sz));
    const clear=(p:Point,gate=false)=>{
        const x=(p[0]+left+ox)*sx,z=(p[1]+bottom+oz)*sz;
        for(let i=Math.ceil(x-radius*sx-.5);i<=Math.floor(x+radius*sx+.5);i++)
            for(let j=Math.ceil(z-radius*sz-.5);j<=Math.floor(z+radius*sz+.5);j++){
                if(Math.hypot(Math.max(0,Math.abs(x-i)-.5)/sx,Math.max(0,Math.abs(z-j)-.5)/sz)>radius) continue;
                if(!available(cells.get(key(i,j)),gate))return false;
            }
        return true;
    };
    type Node={p:Point; prev?:Node; grade:number; length:number};
    const seen=new Map<number[],Node>(), queue:number[][]=[];
    for(const path of trails.paths) for(let i=1;i<path.length;i++){
        const a=path[i-1],b=path[i],n=Math.ceil(gapDistance(a,b)*Math.max(sx,sz)*2);
        for(let k=0;k<n;k++){
            const p:Point=[a[0]+(b[0]-a[0])*k/n,a[1]+(b[1]-a[1])*k/n];
            const c=at(p);
            if(!available(c)||seen.has(c)||!clear(p))continue;
            seen.set(c,{p,grade:0,length:0});queue.push(c);
        }
    }
    const dirs=[[1,0],[-1,0],[0,1],[0,-1],[1,1],[-1,-1],[1,-1],[-1,1]];
    // Sample the height field continuously, including both shoulders.
    const height=(p:Point)=>{
        const x=(p[0]+left+ox)*sx,z=(p[1]+bottom+oz)*sz;
        const i=Math.floor(x),j=Math.floor(z),u=x-i,v=z-j;
        let h=0;
        for(let a=0;a<=1;a++)for(let b=0;b<=1;b++){
            const weight=(a?u:1-u)*(b?v:1-v);
            if(weight<1e-6)continue;
            const cell=cells.get(key(i+a,j+b));
            if(!cell)return NaN;
            h+=weight*cell[2]/sy;
        }
        return h;
    };
    const fits=(a:Point,b:Point,fair=false)=>{
        const length=gapDistance(a,b),n=Math.ceil(length*(fair?5:1));
        const dx=(b[0]-a[0])/length,dz=(b[1]-a[1])/length;
        const start=height(a),end=height(b);
        if(!Number.isFinite(start+end)||Math.abs(start-end)>length*limit/100+.001)return false;
        for(let k=0;k<=n;k++){
            const t=k/n,x=a[0]+t*length*dx,z=a[1]+t*length*dz;
            if(!clear([x,z]))return false;
            const h=start+t*(end-start);
            for(const side of [-radius,0,radius]){
                const delta=height([x-side*dz,z+side*dx])-h;
                if(!Number.isFinite(delta)||Math.abs(delta)>(fair?.232:.25))return false;
            }
        }
        return true;
    };
    const usable=new Map<number,boolean>();
    const samples=new Map<ReturnType<typeof key>,number[]>();
    function sample(x:number,z:number){
        const id=key(x,z);if(samples.has(id))return samples.get(id);
        const p=world(x,z),cell=at(p);
        if(!available(cell))return;
        const h=height(p);
        if(!Number.isFinite(h))return;
        const c=[x,z,h*sy,0];samples.set(id,c);return c;
    }
    // Dense grids already resolve metre-scale turns. Reserve half-cell steps for coarser terrain.
    if(!fast&&Math.min(sx,sz)<.8)for(const i of [-1,1])for(const j of [-1,1])dirs.push([2*i,j],[i,2*j],[1.5*i,.5*j],[.5*i,1.5*j],[1.5*i,j],[i,1.5*j]);
    // Score each arrival direction separately. Integral costs permit bounded
    // queues and deterministic ties. Keep enough room for the native turns.
    const cosine=(parent:Node,p:Point)=>{
        if(!parent.prev)return 1;
        const a=parent.prev.p,b=parent.p;
        return ((b[0]-a[0])*(p[0]-b[0])+(b[1]-a[1])*(p[1]-b[1]))/
            Math.max(.0001,gapDistance(a,b)*gapDistance(b,p));
    };
    type State={cell:number[],node:Node,id:number};
    const buckets:State[][]=[queue.map(cell=>({cell,node:seen.get(cell)!,id:0}))];
    const costs=new Map<number,number>();
    const roots=new Set(queue);
    let visits=0;
    for(let cost=0;cost<buckets.length;cost++)for(const entry of buckets[cost]??[]){
        if(entry.id&&costs.get(entry.id)!==cost)continue;
        if(++visits%160===0){if(check)check.visited=visits;yield 18+Math.min(40,Math.floor(40*visits/(levels.length*8)));}
        const {cell:c,node:parent}=entry;
        const real=at(parent.p);if(real&&!seen.has(real))seen.set(real,parent);
        for(const [i,j] of dirs){
            const q=sample(c[0]+i,c[1]+j);
            if(!q||roots.has(at(pos(q))!)||slope(c,q)>limit)continue;
            const p=pos(q),turn=cosine(parent,p);
            if(turn<.15)continue;
            const id=key(q[0],q[1])*1024+(i+3)*32+(j+3);
            const step=gapDistance(p,parent.p);
            const score=cost+Math.max(1,Math.round(step+20*(1-turn)));
            if((costs.get(id)??Infinity)<=score)continue;
            // Each directed edge has fixed endpoints within this immutable survey.
            if(!usable.has(id))usable.set(id,clear(p)&&clear([(p[0]+parent.p[0])/2,(p[1]+parent.p[1])/2])&&fits(parent.p,p));
            if(!usable.get(id))continue;
            costs.set(id,score);
            const node={p,prev:parent,length:parent.length+step,grade:Math.max(parent.grade,slope(c,q))};
            (buckets[score]??=[]).push({cell:q,node,id});
        }
    }
    if(check)check.reached=seen.size;
    const candidates:GateSite[]=[];
    let n=0;
    for(const line of rails) {
        if(++n%28===0)yield 60+Math.floor(38*n/rails.length);
        if(guards.has(line))continue;
        for(let k=1;k<line.length;k++) {
            const a=line[k-1],b=line[k],len=gapDistance(a,b);
            if(len<.001)continue;
            const p:Point=[(a[0]+b[0])/2,(a[1]+b[1])/2];
            const c=at(p);
            if(!perimeter(p,[(a[1]-b[1])/len,(b[0]-a[0])/len]))continue;
            const edge=nearestBoundary(p,native);




            const report=check?.byEdge?.[edge];
            if(report)report.total++;
            if(check)check.samples++;
            if(!available(c,true))continue;
            const nx=(a[1]-b[1])/len,nz=(b[0]-a[0])/len;
            // At a terminal point sample the width across the gate, not a disk protruding
            // past the landfill. Every cross section still requires real surveyed cells.
            const across=(q:Point)=>{
                for(let k=-(radius+1);k<=radius+1;k+=.5)
                    if(!available(at([q[0]+k*nz,q[1]-k*nx]),true))return false;
                return true;
            };
            if(!across(p))continue;
            if(check)check.local++;if(report)report.clear++;
            let best:Node|undefined;
            for(const sign of [-1,1])for(let d=2;d<=14;d+=2){
                const q=at([p[0]+nx*d*sign,p[1]+nz*d*sign]);
                const parent=q&&seen.get(q);
                if(!parent||cosine(parent,p)<-.001)continue;
                if(report)report.near=true;
                const length=gapDistance(p,parent.p);
                if(length<radius+1 || Math.abs((p[0]-parent.p[0])*nx+(p[1]-parent.p[1])*nz)<length*.76)continue;
                let valid=true,grade=parent.grade,previous=c;
                for(let j=0;j<=Math.ceil(length);j++){
                    const t=j/Math.ceil(length);
                    const point:Point=[p[0]+(parent.p[0]-p[0])*t,p[1]+(parent.p[1]-p[1])*t];
                    const cell=at(point);
                    if(!cell||!(j<=radius?across(point):clear(point,j<=6))){valid=false;break;}
                    grade=Math.max(grade,slope(previous,cell));previous=cell;
                    if(grade>limit){valid=false;break;}
                }
                if(valid&&(!best||grade<best.grade||grade===best.grade&&parent.length+length<best.length))
                    best={p,prev:parent,grade,length:parent.length+length};
            }
            const route:Point[]=[];
            for(let node:Node|undefined=best;node;node=node.prev)route.push(node.p);
            route.reverse();
            candidates.push({id:edge+"/"+p.map(v=>v.toFixed(3)).join("/"),edge,normal:pointsIn(p,[nx,nz])?[-nx,-nz]:[nx,nz],at:p,grade:best?.grade??Infinity,route,distance:best?.length??Infinity});
        }
    }
    const result:GateSite[]=[];
    // Stable fence positions do not move when Fill Low changes the route ranking.
    for(const g of candidates){
        if(result.some(q=>q.edge===g.edge&&gapDistance(q.at,g.at)<8))continue;
        result.push(g);
    }
    // Simplify the grid walk only after spacing, leaving the terminal crossing untouched.
    const safe=(a:Point,b:Point)=>{
        const n=Math.max(1,Math.ceil(gapDistance(a,b)*Math.max(2,4*sx,4*sz)));
        let prev=at(a);
        if(!available(prev)||!clear(a))return false;
        for(let k=1;k<=n;k++){
            const p:Point=[a[0]+(b[0]-a[0])*k/n,a[1]+(b[1]-a[1])*k/n];
            const c=at(p);
            if(!available(c)||!clear(p)||slope(prev!,c)>limit)return false;
            prev=c;
        }
        return true;
    };
    const mix=(a:Point,b:Point,t:number):Point=>[a[0]+(b[0]-a[0])*t,a[1]+(b[1]-a[1])*t];
    for(const g of result){
        const raw=g.route;
        if(raw.length<4)continue;
        yield 98;
        const line=[raw[0]];
        for(let i=0;i<raw.length-2;){
            let j=Math.min(raw.length-2,i+14);
            while(j>i+1&&!safe(raw[i],raw[j]))j--;
            line.push(raw[j]);i=j;
        }
        const smooth=[line[0]];
        for(let i=1;i<line.length-1;i++){
            const a=line[i-1],b=line[i],c=line[i+1];
            const p=mix(b,a,Math.min(.35,5/gapDistance(a,b)));
            const q=mix(b,c,Math.min(.35,5/gapDistance(b,c)));
            const m=mix(mix(p,b,.5),mix(b,q,.5),.5);
            if(safe(smooth[smooth.length-1],p)&&safe(p,m)&&safe(m,q)&&safe(q,c))smooth.push(p,m,q);
            else smooth.push(b);
        }
        smooth.push(line[line.length-1],g.at);
        const length=smooth.reduce((sum,p,i)=>i?sum+gapDistance(p,smooth[i-1]):0,0);
        // Recheck the assembled route. Rounding either end of a segment can change
        // which terrain samples the native metre-by-metre check crosses.
        const valid=smooth.slice(1,-1).every((b,i)=>{
            const a=smooth[i],n=Math.ceil(gapDistance(a,b));
            if(!safe(a,b))return false;
            let prev=at(a)!;
            for(let k=1;k<=n;k++){
                const c=at(mix(a,b,k/n));
                if(!available(c)||slope(prev,c)>limit)return false;
                prev=c;
            }
            return true;
        });
        if(valid&&smooth.slice(1,-1).every((b,i)=>fits(smooth[i],b))&&length<g.distance&&smooth.slice(2).every((p,i)=>cosine({p:smooth[i+1],grade:0,length:0,prev:{p:smooth[i],grade:0,length:0}},p)>=-.001)){g.route=smooth;g.distance=length;}
    }
    // Optimize a sequence of bends together. A move can be viable even when
    // either end of that move in isolation would exceed the terrain limit.
    const fairRoute=(source:Point[],fixed:number,insert=0):Point[]=>{
        const turn=(a:Point,b:Point,c:Point)=>{
            const d=gapDistance(a,b)*gapDistance(b,c);
            const cos=((b[0]-a[0])*(c[0]-b[0])+(b[1]-a[1])*(c[1]-b[1]))/Math.max(.0001,d);
            return Math.acos(Math.min(1,Math.max(-1,cos)));
        };
        const refine=!insert;let path=source.slice();
        const last=source.length-1;
        if(last<fixed+3)return path;
        const active=new Set<number>();
        for(let i=fixed+1;i<last;i++)if(turn(source[i-1],source[i],source[i+1])>(refine ? .28 : .85))
            for(let j=Math.max(fixed+1,i-4);j<=Math.min(last-2,i+4);j++)active.add(j);
        type Step={p:Point,prev?:Step,cost:number};
        for(const step of (refine?[1.35,.7,.33,.15,.07]:[.75,.35,.16,.07])){
            let states:Step[][]=[[{p:path[fixed],cost:0,prev:fixed?{p:path[fixed-1],cost:0}:undefined}]];
            for(let i=fixed+1;i<=last;i++){
                const b=path[i],options=[b];
                if(active.has(i)){
                    const a=path[i-1],c=path[i+1],l=gapDistance(a,c);
                    const dx=(c[0]-a[0])/l,dz=(c[1]-a[1])/l;
                    for(const side of [-4,-3,-2,-1,0,1,2,3,4])for(const along of (refine?[-1,0,1]:[-3,-2,-1,0,1,2,3])){
                        if(!side&&!along)continue;
                        const q:Point=[b[0]+step*(along*dx-side*dz),b[1]+step*(along*dz+side*dx)];
                        if(gapDistance(q,source[i])<=5.75&&clear(q))options.push(q);
                    }
                }
                const next:Step[][]=[];
                for(const p of options){
                    const group:Step[]=[];
                    for(const previous of states){
                        const q=previous[0].p,d=gapDistance(q,p);
                        if(!((!insert||i!==insert&&i!==insert+1)&&p===b&&q===path[i-1])&&(d<2.65||d>11||!fits(q,p,true)))continue;
                        let best:Step|undefined;
                        for(const s of previous){
                            const t=s.prev?turn(s.prev.p,q,p):0;
                            if(t>1.56)continue;
                            const cost=s.cost+t*t+5*t**4+.009*d+.004*gapDistance(p,source[i])**2;
                            if(!best||cost<best.cost)best={p,prev:s,cost};
                        }
                        if(best)group.push(best);
                    }
                    if(group.length)next.push(group);
                }
                if(!next.length)return path;
                states=next;
            }
            let best:Step|undefined=states[0].reduce((a,b)=>a.cost<=b.cost?a:b);
            for(let i=last;best&&i>=fixed;i--){path[i]=best.p;best=best.prev;}
        }
        if(refine){
            for(let i=fixed+1;i<last-1;i++){
                if(turn(path[i-1],path[i],path[i+1])<.95)continue;
                const a=path[i-1],b=path[i],c=path[i+1];
                const j=gapDistance(a,b)>=gapDistance(b,c)?i:i+1;
                const u=path[j-1],v=path[j],m:Point=[(u[0]+v[0])/2,(u[1]+v[1])/2];
                if(gapDistance(u,v)<5.4)continue;
                const trial=fairRoute([...path.slice(0,j),m,...path.slice(j)],fixed,j);
                const peak=Math.max(...trial.slice(i,i+2).map((p,k)=>turn(trial[i+k-1],p,trial[i+k+1])));
                if(peak<turn(a,b,c)&&fits(trial[j-1],trial[j],true)&&fits(trial[j],trial[j+1],true))return trial;
            }
        }
        return path;
    };
    for(const g of result){
        // Fair only the inside approach. Lock the loop attachment and the entire
        // gate crossing. Reject shortcuts across protected cells or steep shoulders.
        if(g.route.length>=4){
            const line=g.route.slice(),original=g.route;
            const turn=(a:Point|undefined,b:Point,c:Point|undefined)=>{
                if(!a||!c)return 0;
                const dot=((b[0]-a[0])*(c[0]-b[0])+(b[1]-a[1])*(c[1]-b[1]))/Math.max(.001,gapDistance(a,b)*gapDistance(b,c));
                return Math.acos(Math.min(1,Math.max(-1,dot)));
            };
            for(let pass=0;pass<6;pass++){
                if(pass===3)yield 99;
                for(let j=1;j<line.length-2;j++){
                    const i=pass%2?line.length-2-j:j;
                    const a=line[i-1],b=line[i],c=line[i+1],u=gapDistance(a,b),v=gapDistance(b,c);
                    if(u+v<.01)continue;
                    const target=mix(a,c,u/(u+v));
                    const angles=(p:Point)=>[turn(line[i-2],a,p),turn(a,p,c),turn(p,c,line[i+2])];
                    const before=angles(b);
                    if(Math.max(...before)<.05)continue;
                    const cost=(v:number[])=>v.reduce((n,t)=>n+t*t,0);
                    for(const f of [.65,.3,.12]){
                        const q=mix(b,target,f);
                        if(gapDistance(q,b)<.015||gapDistance(q,original[i])>2.5||
                            gapDistance(a,q)<2.6||gapDistance(q,c)<2.6)continue;
                        const after=angles(q);
                        if(Math.max(...after)>Math.max(...before)+.0001||cost(after)>=cost(before))continue;
                        if(fits(a,q,true)&&fits(q,c,true)){line[i]=q;break;}
                    }
                }
            }
            g.route=line;
            g.distance=line.slice(1).reduce((n,p,i)=>n+gapDistance(line[i],p),0);
        }
        let cached:Point[]|undefined;
        if(g.route.length>1)g.fair=()=> (cached??=fairRoute(g.route,0)).slice();
        // The connector may prepend an anchor. Compare the complete trunk and
        // copy arrays out so later draft edits never mutate the cached branch.
        let joined:{key:string;line:Point[]}|undefined;
        if(g.route.length>1)g.join=(trunk:Point[])=>{
            const key=JSON.stringify(trunk);
            if(joined?.key===key)return joined.line.slice();
            const branch=g.route;
            const angle=(a:Point,b:Point,c:Point)=>
               ((a[0]-b[0])*(c[0]-b[0])+(a[1]-b[1])*(c[1]-b[1]))/Math.max(.001,gapDistance(a,b)*gapDistance(c,b));
            let best:Point[]|undefined,score=-Infinity;
            for(let j=branch.length-2;j>=1;j--){
                const q=branch[j];
                if(trunk.some(p=>gapDistance(p,q)<3.8))break;
                for(let i=1;i<trunk.length-1;i++){
                    const p=trunk[i],dist=gapDistance(p,q);
                    if(dist<4||dist>15||angle(trunk[i+1],p,q)>.72||angle(trunk[i-1],p,q)>.55||
                       angle(p,q,branch[j+1])>-.2||!fits(p,q))continue;
                    const value=j*3-dist-10*angle(trunk[i+1],p,q);
                    if(value>score){best=trunk.slice(0,i+1).concat(branch.slice(j));score=value;}
                }
            }
            if(!best)return;
            let split=0;while(split+1<best.length&&best[split+1]===trunk[split+1])split++;
            const line=fairRoute(best,split+1);joined={key,line};return line.slice();
        };
        if(g.route.length>1&&g.distance>Math.max(40,2.2*gapDistance(g.at,g.route[0]))){
            g.route=[];g.detour=true;
        }
    }
    return result.sort((a,b)=>a.grade-b.grade||a.distance-b.distance||a.edge-b.edge);
}


export const finishTick=6*phaseTicks;
export function designFrame(plan:Preview,tick:number,kind:number){
    const progress=(i:number)=>Math.max(0,Math.min(1,tick/phaseTicks-i));
    const planting=progress(kind?0:1), paths=progress(kind?1:0);
    const flora=plan.candidates.filter(c=>c.kind!=="fixture");
    const props=plan.candidates.filter(c=>c.kind==="fixture");
    return {
        candidates:flora.slice(0,Math.floor(planting*flora.length)).concat(props.slice(0,Math.floor(progress(5)*props.length))),
        lights:(plan.lights??[]).slice(0,Math.floor(progress(4)*(plan.lights?.length??0))),
        paths:prefix(plan.paths,paths),
        entrances:paths===1?plan.entrances:[],
        conflicts:paths===1?plan.conflicts:[],
        fence:tick<3*phaseTicks?prefix(plan.oldRails,1-progress(2)):prefix(plan.replacement,progress(3))
    };
}
export const meters=(lines:Point[][])=>lines.reduce((total,line)=>total+line.reduce((n,p,i)=>i?n+gapDistance(line[i-1],p):n,0),0);
export function estimate(plan:Preview,kind:number,surface:number,style:string,soil:number){
    const path=meters(plan.paths),base=path*plan.pathWidth;
    const count=(k:string)=>plan.candidates.filter(c=>c.kind===k).length;
    const rows=[
        {name:"Paths",units:Math.round(base),unit:["m2 earth","m2 gravel","m2 paved"][surface],rate:[1,3,6][surface]},
        {name:"Planting",units:count("sapling"),unit:"saplings",rate:12},
        {name:"Remove fence",units:Math.round(meters(plan.oldRails)),unit:"m",rate:1},
        {name:style,units:Math.round(meters(plan.replacement)),unit:"m",rate:style==="Tall wood"?6:4},
        {name:"Lighting",units:plan.lights?.length??0,unit:"lamps",rate:80},
        {name:"Furnishings",units:count("fixture"),unit:"items",rate:100}
    ];
    if(kind)[rows[0],rows[1]]=[rows[1],rows[0]];
    return {rows,soil,shrubs:kind?count("edge"):0,aggregate:surface?Math.round(base*.08):0};
}

function nearestBoundary(p:Point,native:Point[]){
    let edge=0,nearest=Infinity;
    native.forEach((v,i)=>{
        const d=gapDistance(p,projectTo(p,v,native[(i+1)%native.length]));
        if(d<nearest){nearest=d;edge=i;}
    });
    return edge;
}

// Keep original edge IDs but draw and hit-test the exposed rails only.
export function displayEdges(native:Point[],rails:Point[][],surfaces:Point[][]=[]){
    const exposed=perimeterCheck(native,{surfaces});
    const groups=native.map(()=>[] as Point[][]);
    for(const rail of rails)for(let j=1;j<rail.length;j++){
        const a=rail[j-1],b=rail[j],dx=b[0]-a[0],dy=b[1]-a[1];
        const count=Math.ceil(Math.hypot(dx,dy)/2);
        const at=(t:number):Point=>[a[0]+dx*t/count,a[1]+dy*t/count];
        for(let k=0;k<count;k++){
            const p=at(k+.5);
            if(exposed(p,[-dy,dx]))groups[nearestBoundary(p,native)].push([at(k),at(k+1)]);
        }
    }
    return groups;
}





// Split only the map and picker. Construction still receives the original rail IDs.
export function exposedSides(native:Point[],rails:Point[][],surfaces:Point[][]=[]){
    const groups:{lines:Point[][];parent:number;axis:Point;length:number}[]=[];
    for(const [parent,lines] of displayEdges(native,rails,surfaces).entries()){
        for(const line of lines){
            const [a,b]=line,len=gapDistance(a,b);
            if(len<.001)continue;
            const axis:Point=[(b[0]-a[0])/len,(b[1]-a[1])/len];
            const adjacent=(q:typeof groups[number])=>q.parent===parent&&
                Math.abs(axis[0]*q.axis[0]+axis[1]*q.axis[1])>.866&&
                q.lines.some(l=>l.some(p=>gapDistance(p,a)<.35||gapDistance(p,b)<.35));
            const connected=groups.filter(adjacent);
            let g=connected[0];
            if(!g){g={parent,lines:[],axis,length:0};groups.push(g);}
            g.lines.push(line);g.length+=len;
            for(const other of connected.slice(1)){
                if(Math.abs(other.axis[0]*g.axis[0]+other.axis[1]*g.axis[1])<=.866)continue;
                g.lines.push(...other.lines);g.length+=other.length;
                groups.splice(groups.indexOf(other),1);
            }
        }
    }
    return groups;
}
export function sideIndex(groups:ReturnType<typeof exposedSides>,site:GateSite){
    let best=-1,min=Infinity;
    groups.forEach((group,i)=>{
        for(const [a,b] of group.lines){
            const d=gapDistance(site.at,a)+gapDistance(site.at,b)-gapDistance(a,b);
            if(d<min){min=d;best=i;}
        }
    });
    return min<.25?best:-1;
}
