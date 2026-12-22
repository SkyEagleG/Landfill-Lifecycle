import { estimateEdgeBalance, getBounds, gradingSectionEdge, inwardLayouts, inside } from "./landfill-grading-draft-model";
import type { Edge, EdgeChoice, GradeProfile, InwardLayout, MapPoint, Mound, Zone } from "./landfill-grading-draft-model";
import { moundHitsPlat, platFeatureName } from "./landfill-plat-survey";
import type { PlatFeature } from "./landfill-plat-survey";

const buffer = 4;
const padRadius = 6;
export type MeasuredReceivingSpace = {
    volumes: ReadonlyMap<number, number>;
    terrainClear: (point: MapPoint, radius: number) => boolean;
};
export type MoundSpace = {
    clearWidth: number;
    requiredHeight: number;

    availableWidth: number;
    requiredSpacing: number;
    availableSpacing?: number;
    requiredCount: number;
    foundCount: number;
    limit: string;
};
export const moundName = (layout: InwardLayout) => layout === "crest" ? "Mound behind the crest" :
    layout === "uniform" ? "Uniform spread layer" : layout === "oblongPad" ? "Oblong flat pad" : layout === "widePad" ? "Wide flat pad" : layout === "central" ? "Central mound" : layout === "plateau" ? "Central mound with 12 m flat pad" : `${layout} mounds`;

export function moundClearance(volume: number, layout: InwardLayout) {
    const count = typeof layout === "number" ? layout : 1;
    // Rounded top at t < .2 removes .2³/4 of cone volume. Match the native profile.
    // Truncate the cone at the pad radius, with room for a native-grid tie-in at the toe.
    const adaptive = layout === "widePad" || layout === "oblongPad";
    const radius = adaptive ? Math.max(18, Math.cbrt(18 * volume / Math.PI / (1 - .36 ** 3)) + 6) : layout === "plateau" ? Math.cbrt(12 * volume / Math.PI + padRadius ** 3) + 2
        : Math.max(3, Math.cbrt(12 * volume / (Math.PI * count * .998)));
    return { radius, addedHeight: adaptive ? (radius * .64 - 6) / 6 : (layout === "plateau" ? radius - padRadius : radius * .9) / 4, clearWidth: 2 * (radius + buffer),
        centreSpacing: 2 * radius + buffer };
}

function segmentDistance(point: MapPoint, a: MapPoint, b: MapPoint) {
    const dx = b[0] - a[0], dz = b[1] - a[1];
    const t = Math.max(0, Math.min(1, ((point[0] - a[0]) * dx + (point[1] - a[1]) * dz) / (dx * dx + dz * dz || 1)));
    return Math.hypot(point[0] - a[0] - t * dx, point[1] - a[1] - t * dz);
}

function boundaryDistance(point: MapPoint, outline: readonly MapPoint[]) {
    return outline.reduce((min, a, i) => Math.min(min, segmentDistance(point, a, outline[(i + 1) % outline.length])), Infinity);
}

function polygonCenter(outline: readonly MapPoint[]): MapPoint {
    let area = 0, x = 0, z = 0;
    for (let i = 0; i < outline.length; i++) {
        const a = outline[i], b = outline[(i + 1) % outline.length];
        const cross = a[0] * b[1] - b[0] * a[1];
        area += cross; x += (a[0] + b[0]) * cross; z += (a[1] + b[1]) * cross;
    }
    return area ? [x / (3 * area), z / (3 * area)] : outline[0];
}

export function findMoundLayouts(...args: Parameters<typeof sampleMoundLayouts>) {
    const work = sampleMoundLayouts(...args);
    for (;;) {
        const step = work.next();
        if (step.done) return step.value;
    }
}

export function* sampleMoundLayouts(outline: readonly MapPoint[], edge: Edge, choice: EdgeChoice, volume: number,
    zones: readonly Zone[], features: readonly PlatFeature[], reserved: readonly Mound[] = [],
    cornerSetback = 0, allowCombined = false, measurements?: Map<InwardLayout, MoundSpace>,
    terrainClear?: MeasuredReceivingSpace["terrainClear"], only?: readonly InwardLayout[], firstFit = false) {
    const layouts = new Map<InwardLayout, Mound[]>();
    if (volume < .5) return layouts;
    const approved = gradingSectionEdge(edge, choice);
    if (!approved) return layouts;
    const bounds = getBounds(outline);
    const nearbyFeatures = features.filter(feature => {
        const reach = Math.max(16, moundClearance(volume * 1.01, "widePad").radius, moundClearance(volume * 1.01, "central").radius) + Math.max(buffer, feature.terrainBlendWidth ?? 0);
        return feature.minX <= bounds.maxX + reach && feature.maxX >= bounds.minX - reach &&
            feature.minZ <= bounds.maxZ + reach && feature.maxZ >= bounds.minZ - reach;
    });
    const span = Math.max(bounds.maxX - bounds.minX, bounds.maxZ - bounds.minZ);
    const step = Math.max(8, span / 42);
    const central = polygonCenter(outline);
    const positions: MapPoint[] = [];
    for (let x = bounds.minX + step / 2; x < bounds.maxX; x += step)
        for (let z = bounds.minZ + step / 2; z < bounds.maxZ; z += step)
            if (inside(outline, x, z)) positions.push([x, z]);
    // Supplement the grid with candidates aligned to the selected crest.
    const inwardZones = zones.filter(zone => zone.side > 0);
    const selectedRun = inwardZones.find(zone => zone.edge.index === edge.index)?.side ?? 0;
    for (let offset = 0; offset <= 36; offset += 4) {
        const across = selectedRun + 8 + offset;
        const center: MapPoint = [approved.center[0] + across * edge.inward[0], approved.center[1] + across * edge.inward[1]];
        if (inside(outline, ...center)) positions.push(center);
    }
    const distance = (a: MapPoint, b: MapPoint) => Math.hypot(a[0] - b[0], a[1] - b[1]);
    for (const layout of only ?? inwardLayouts) {
        yield;
        const count = typeof layout === "number" ? layout : 1;
        // A cone sized to the continuous volume can come up short on the native
        // heightmap. Leave a small capacity margin while checking the full footprint.
        const space = moundClearance(layout === "plateau" ? volume : volume * 1.01, layout);
        const { radius } = space;

        const inDestination = (point: MapPoint) => {
            if ((layout === "central" || layout === "plateau") && distance(point, central) > span * .25) return false;
            return layout !== "crest" || distance(point, approved.center) <= selectedRun + radius + 20;
        };
        const candidates = positions.filter(inDestination);
        const clear: MapPoint[] = [];
        let checked = 0;
        const fitsGround = (point:MapPoint,r:number) =>
            boundaryDistance(point, outline) >= r + buffer &&
            (!cornerSetback || [edge.start,edge.end].every(c=>distance(point,c)>=r+cornerSetback)) &&
            inwardZones.every(z=>!inside(z.points,...point) && boundaryDistance(point,z.points)>=r+buffer) &&
            (!terrainClear || terrainClear(point,r)) && !moundHitsPlat(point,r,nearbyFeatures,buffer);
        for(const point of candidates){
            if(checked++ % 16 === 0) yield;
            if(reserved.some(m=>distance(point,m.point)<radius+m.radius+buffer) && (!allowCombined || layout==="widePad" || layout==="oblongPad" || count>1)) continue;
            if(fitsGround(point,radius)) clear.push(point);
        }
        const target=layout==="crest"?approved.center:central;
        const competing=new Set(inwardZones.map(z=>z.edge.index)).size>1 || reserved.length>0;
        let picked:Mound[]=[];
        // Refit all positions when other banks consume space. Try opposite sides first,
        // then a local or central seed if the first packing is too tight.
        const cluster=choice.spacing==="cluster", spread=choice.spacing==="spread";
        for(const seed of (count===1?[0]:cluster?[2,0,1]:spread?[1,0,2]:competing?[2,1,0]:[1,0,2])){
            const trial:Mound[]=[];
            let pool=clear.slice();
            while(trial.length<count && pool.length){
                yield;
                const score=(p:MapPoint)=>{
                    const near=distance(p,approved.center);
                    if(!trial.length) return seed===1?distance(p,central):seed===2?-near:-distance(p,target);
                    const apart=Math.min(...trial.map(m=>distance(p,m.point)));
                    if(cluster) return -Math.max(...trial.map(m=>distance(p,m.point))) - .05*near;
                    return apart-(competing && !spread ? .35 : 0)*near;
                };
                let best=0, value=score(pool[0]);
                for(let i=1;i<pool.length;i++){
                    const next=score(pool[i]);
                    if(next>value){best=i; value=next;}
                }
                const [point]=pool.splice(best,1);
                if(allowCombined && !combinedReceivingHillFits({point,radius},reserved)) continue;
                trial.push({point,radius});
                pool=pool.filter(p=>distance(p,point)>=(spread?1.6:1)*(2*radius+buffer));
            }
            // Explicit layouts must actually be distinct. Automatic only needs clearance.
            if (count > 1 && trial.length === count && (spread || cluster)) {
                const minGap = 2 * radius + buffer;
                const linked = new Set([trial[0]]);
                for (const a of linked) for (const b of trial)
                    if (distance(a.point,b.point) <= 1.45 * minGap) linked.add(b);
                if (cluster && linked.size !== count) continue;
                if (spread && trial.some((a,i)=>trial.slice(i+1).some(b=>distance(a.point,b.point)<1.6*minGap))) continue;
            }
            if(trial.length>picked.length) picked=trial;
            if(picked.length===count) break;
        }
        if(picked.length===count){
            // Broaden dispersed mounds equally toward 1:6. Retain the minimum
            // footprint when multiple banks compete for receiving area.
            if(count>1 && !competing && !spread){
                let lo=radius, hi=radius*Math.cbrt(6/4);
                for(let step=0;step<7;step++){
                    yield;
                    const r=step===0?hi:(lo+hi)/2;
                    if(picked.every((m,i)=>picked.slice(i+1).every(n=>distance(m.point,n.point)>=2*r+buffer)
                        && fitsGround(m.point,r))) lo=r;
                    else hi=r;
                    if(hi-lo<.002) break;
                }
                for(const m of picked) m.radius=lo;
            }
            // Reserve verified downhill tie-in room for the absolute-level pad.
            if(layout==="plateau" || layout==="widePad" || layout==="oblongPad"){
                for(let extra=layout==="plateau"?12:Math.max(12,Math.ceil(radius*.45));extra>=2;extra-=2){
                    yield;
                    const r=radius+extra;
                    const point=clear.filter(p=>reserved.every(m=>distance(p,m.point)>=r+m.radius+buffer))
                        .sort((a,b)=>distance(a,central)-distance(b,central)).find(p=>fitsGround(p,r));
                    if(point){ picked=[{point,radius:r}];break; }
                }
            }
            layouts.set(layout,picked);
            if (firstFit) return layouts;
        }
        if (measurements) {
            let bestRadius = 0;
            let limit = "No clear surveyed location in this destination.";
            for (const point of candidates) {
                if (checked++ % 16 === 0) yield;
                const limits = [
                    { radius: boundaryDistance(point, outline) - buffer, name: "Landfill boundary." },
                    ...inwardZones.map(zone => ({
                        radius: inside(zone.points, ...point) ? -1 : boundaryDistance(point, zone.points) - buffer,
                        name: `Grading footprint on Edge ${zone.edge.index + 1}.`,
                    })),
                    ...reserved.map(mound => ({ radius: distance(point, mound.point) - mound.radius - buffer, name: "Another receiving mound." })),
                ];
                if (cornerSetback) limits.push({
                    radius: Math.min(distance(point, edge.start), distance(point, edge.end)) - cornerSetback,
                    name: "Reserved corner ground.",
                });
                const physical = limits.reduce((best, item) => item.radius < best.radius ? item : best);
                if (physical.radius <= bestRadius) continue;
                const feature = nearbyFeatures.find(item => moundHitsPlat(point, physical.radius, [item], buffer));
                const gradingConflict = terrainClear && !terrainClear(point, physical.radius);
                let available = physical.radius;
                if (feature || gradingConflict) {
                    let low = bestRadius, high = available;
                    for (let index = 0; index < 7; index++) {
                        const middle = (low + high) / 2;
                        if (moundHitsPlat(point, middle, nearbyFeatures, buffer) || (terrainClear && !terrainClear(point, middle))) high = middle;
                        else low = middle;
                    }
                    available = low;
                }
                if (available <= bestRadius) continue;
                bestRadius = available;
                limit = feature ? platFeatureName(feature) : gradingConflict ? "Measured grading footprint." : physical.name;
            }
            const spacing = picked.flatMap(({ point }, index) => picked.slice(index + 1).map(other => distance(point, other.point)));
            measurements.set(layout, { clearWidth: space.clearWidth, availableWidth: bestRadius > 0 ? 2 * (bestRadius + buffer) : 0,
                requiredHeight: space.addedHeight * (radius / (picked[0]?.radius ?? radius)) ** 2,
                requiredSpacing: spread && count>1 ? 1.6*space.centreSpacing : space.centreSpacing, availableSpacing: spacing.length ? Math.min(...spacing) : undefined,
                requiredCount: count, foundCount: picked.length,
                limit:                     picked.length < count && bestRadius >= radius && count > 1 ? "Too few positions meet the required spacing." : limit });
        }
    }
    return layouts;
}

function roundedWeight(t: number) { return t < .2 ? .9 - 2.5*t*t : Math.max(0,1-t); }

function combinedReceivingHillFits(candidate: Mound, prior: readonly Mound[]) {
    const connected = [candidate];
    const remaining = [...prior];
    for (let i = 0; i < connected.length; i++) {
        const mound = connected[i];
        for (let j = remaining.length - 1; j >= 0; j--) {
            const other = remaining[j];
            if (Math.hypot(mound.point[0] - other.point[0], mound.point[1] - other.point[1]) < mound.radius + other.radius)
                connected.push(...remaining.splice(j, 1));
        }
    }
    if (connected.length === 1) return true;
    const rise = (x: number, z: number) => connected.reduce((sum, { point, radius }) =>
        sum + radius * roundedWeight(Math.hypot(x - point[0], z - point[1]) / radius) / 4, 0);
    const allowed = (x: number, z: number) => 
        Math.abs(rise(x, z) - rise(x + 1, z)) <= .265 &&
        Math.abs(rise(x, z) - rise(x, z + 1)) <= .265;
    for (const { point: [x, z], radius } of connected) {
        if (!allowed(x, z)) return false;
        for (let px = Math.floor(x - radius); px <= x + radius; px++)
            for (let pz = Math.floor(z - radius); pz <= z + radius; pz++)
                if (Math.hypot(px - x, pz - z) <= radius && !allowed(px, pz)) return false;
    }
    return true;
}

export function* sampleDraftMounds(outline: readonly MapPoint[], edges: readonly Edge[],
    choices: Readonly<Record<number, EdgeChoice>>, zones: readonly Zone[], profiles?: readonly GradeProfile[],
    features?: readonly PlatFeature[], cornerSetback = 0, measured?: MeasuredReceivingSpace): Generator<void, Record<number, Mound[]>> {
    const byEdge: Record<number, Mound[]> = {};
    if (!features) return byEdge;
    const reserved: Mound[] = [];
    const group=edges.filter(e=>choices[e.index]?.sharedCentral && choices[e.index].inwardLayout && choices[e.index].inwardLayout!=="crest");
    if(group.length>1){
        const first=group[0], grade=choices[first.index], kind=grade.inwardLayout!;
        const shares=group.map(e=>measured?.volumes.get(e.index) ?? estimateEdgeBalance(e,choices[e.index],profiles)?.surplus ?? 0);
        if(shares.some(v=>v<.5) || group.some(e=>choices[e.index].inwardLayout!==kind || typeof kind==="number" && (choices[e.index].spacing??"auto")!==(grade.spacing??"auto"))) return byEdge;
        const fit=yield* sampleMoundLayouts(outline,first,grade,shares.reduce((a,b)=>a+b,0),zones,features,[],
            7,false,undefined,measured?.terrainClear,[kind]);
        const points=fit.get(kind);
        if(!points) return byEdge;
        for(const e of group) byEdge[e.index]=points;
        reserved.push(...points);
    }
    for (const edge of edges) {
        const choice = choices[edge.index];
        if (!choice?.inwardLayout || choice.inwardLayout==="uniform" || byEdge[edge.index]) continue;
        const volume = measured?.volumes.get(edge.index) ?? estimateEdgeBalance(edge, choice, profiles)?.surplus;
        if (!volume) continue;
        const setback = choice.treatment === "inward" && !choice.section ? Math.max(7, cornerSetback) : cornerSetback;
        const layouts = yield* sampleMoundLayouts(outline, edge, choice, volume, zones, features, reserved,
            setback, false, undefined, measured?.terrainClear, [choice.inwardLayout]);
        const points = layouts.get(choice.inwardLayout);
        if (!points) continue;
        byEdge[edge.index] = points;
        reserved.push(...points);
    }
    return byEdge;
}
