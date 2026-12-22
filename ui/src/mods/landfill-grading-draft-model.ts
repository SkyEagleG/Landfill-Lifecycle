import { fitHybridProfiles, hybridEndBlend, hybridHeightChange, terrainSampleOffsets, outwardCrest } from "./landfill-hybrid-profile";

export type SurveyPoint = [number, number, number];
export type MapPoint = [number, number];
export type Treatment = "keep" | "wall" | "outward" | "inward" | "hybrid";
export type Receiver = "interior" | "rim" | "near" | "outer" | "split-interior" | "split-rim";
export type EdgeSection = readonly [start: number, end: number];
export type InwardLayout = "crest" | "central" | "plateau" | "widePad" | "oblongPad" | "uniform" | 2 | 3 | 4 | 5;
export type EdgeChoice = { treatment: Treatment; width: number; receiver: Receiver; section?: EdgeSection;
    ratio?: number; spacing?: "auto" | "spread" | "cluster"; sharedCentral?: boolean; inwardLayout?: InwardLayout };
export type GradeProfile = [edge: number, station: number, crest: number, rim: number, toe: number];
export type GradeTerrainGrid = {
    origin: MapPoint; step: MapPoint; cornerHeights: (number | null)[];
    cornerGround?: number[];
    surveyRun?: number;
};
type GradeTerrain = [cellArea: number, heightScale: number, edges: number[][], grid?: GradeTerrainGrid];
export type GradingProfiles = readonly GradeProfile[] & { terrain?: GradeTerrain };
export type Mound = { point: MapPoint; radius: number };

import {curveRuns} from "./landfill-curve-runs";
export type Edge = {
    curve?: {first:number;last:number;length:number};
    index: number; start: MapPoint; end: MapPoint; center: MapPoint;
    length: number; along: MapPoint; inward: MapPoint;
};

export type Zone = {
    crestLine?: MapPoint[];
    dirt?: boolean;
    edge: Edge; treatment: Exclude<Treatment, "keep" | "hybrid">; halfLength: number; side: number;
    points: MapPoint[]; receiver?: MapPoint; destination?: MapPoint;
    mounds?: Mound[];
};

export const defaultChoice: EdgeChoice = { treatment: "keep", width: 16, receiver: "interior" };
export const widths = [8, 16, 24, 32];
export const ratios = [2, 3, 4, 5, 6, 7, 8, 9, 10];
export const inwardLayouts: readonly InwardLayout[] = ["crest", "central", 2, 3, 4, 5, "plateau", "widePad", "oblongPad"];
const ratioBase = 11;
const treatments: Treatment[] = ["keep", "wall", "outward", "inward", "hybrid"];
const receivers: Receiver[] = ["interior", "rim", "near", "outer", "split-interior", "split-rim"];
export const destinations: Record<Treatment, readonly Receiver[]> = {
    keep: [], wall: [], inward: ["interior", "rim"], outward: ["near", "outer"],
    hybrid: ["split-interior", "split-rim", "interior", "rim", "outer"],
};
export const receiverRadius = 8;
const sectionBase = 512;
const wallReviewDepth = 4;
const gridSize = 72;

export function getEdges(outline: readonly MapPoint[]): Edge[] {
    const signedArea = outline.reduce((sum, point, index) => {
        const next = outline[(index + 1) % outline.length];
        return sum + point[0] * next[1] - next[0] * point[1];
    }, 0);
    const edges:Edge[] = outline.flatMap<Edge>((start, index) => {
        const end = outline[(index + 1) % outline.length];
        const dx = end[0] - start[0], dz = end[1] - start[1];
        const length = Math.hypot(dx, dz);
        if (length < 0.1) return [];
        const along: MapPoint = [dx / length, dz / length];
        const winding = signedArea >= 0 ? 1 : -1;
        return [{ index, start, end, length, along, inward: [-along[1] * winding, along[0] * winding],
            center: [(start[0] + end[0]) / 2, (start[1] + end[1]) / 2] }];
    });
    if(edges.length===outline.length) for(const [i,curve] of curveRuns(edges)) edges[i].curve=curve;
    return edges;
}

function onEdge(edge: Edge, along: number, inset: number): MapPoint {
    return [edge.center[0] + edge.along[0] * along + edge.inward[0] * inset,
        edge.center[1] + edge.along[1] * along + edge.inward[1] * inset];
}

export function mapPoint(point: SurveyPoint): MapPoint {
    return [point[0], point[1]];
}

export function encodeChoices(signature: string, choices: Readonly<Record<number, EdgeChoice>>, count: number): string {
    const values: number[] = [];
    for (let index = 0; index < count; index++) {
        const edited = choices[index];
        const choice = edited && edited.treatment !== "keep" ? edited : defaultChoice;
        const section = choice.section ? choice.section[0] + sectionBase * choice.section[1] : 0;
        const slope = choice.ratio ? choice.ratio + ratioBase *
            (typeof choice.inwardLayout==="number" && choice.spacing && choice.spacing!=="auto" ?
                (choice.spacing==="spread"?9:13)+choice.inwardLayout-2 :
                choice.inwardLayout === "uniform" ? 18 : choice.inwardLayout === "oblongPad" ? 17 : choice.inwardLayout === undefined ? 0 : inwardLayouts.indexOf(choice.inwardLayout) + 1) : 0;
        values.push(treatments.indexOf(choice.treatment), widths.indexOf(choice.width) + widths.length * slope,
            receivers.indexOf(choice.receiver) + receivers.length * section);
    }
    return `${signature}:${values.join(",")}`;
}

export function decodeChoices(values: string, count: number): Record<number, EdgeChoice> {
    if (!values) return {};
    const codes = values.split("|")[0].split(",").map(Number);
    if (codes.length !== count * 3) return {};
    const result: Record<number, EdgeChoice> = {};
    for (let index = 0; index < count; index++) {
        const [treatmentCode, widthCode, receiverCode] = codes.slice(index * 3, index * 3 + 3);
        const slope = Math.floor(widthCode / widths.length);
        const ratio = slope % ratioBase || undefined;
        const code = Math.floor(slope / ratioBase);
        if(code>18) return {};
        const inwardLayout = code===18 ? "uniform" : code===17 ? "oblongPad" : inwardLayouts[code>=9 ? 2+(code-9)%4 : code-1];
        const treatment = treatments[treatmentCode], width = widths[widthCode % widths.length], receiver = receivers[receiverCode % receivers.length];
        if (!treatment || !width || !receiver) return {};
        if (slope > 0 && (!ratio || !ratios.includes(ratio))) return {};
        const range = Math.floor(receiverCode / receivers.length);
        const section: EdgeSection | undefined = range ? [range % sectionBase, Math.floor(range / sectionBase)] : undefined;
        if (section && (section[0] >= section[1] || section[1] >= sectionBase)) return {};
        if (treatment !== "keep") result[index] = { treatment, width,
            receiver: destinations[treatment].includes(receiver) ? receiver : destinations[treatment][0] ?? defaultChoice.receiver,
            section, ratio, inwardLayout, ...(code>=9 && code<=16 ? {spacing:code>=13?"cluster" as const:"spread" as const} : {}) };
    }
    // Shared plans store one identical native footprint reference per donor.
    const saved = readMoundLayout(values);
    const seen = new Map<string, EdgeChoice>();
    for(const [id,points] of Object.entries(saved)){
        const grade=result[+id];
        if(!grade?.inwardLayout || grade.inwardLayout==="crest" || points.length!==(typeof grade.inwardLayout==="number"?grade.inwardLayout:1)) continue;
        const key=JSON.stringify([grade.inwardLayout,grade.spacing??"auto",points]);
        const prior=seen.get(key);
        if(prior) grade.sharedCentral=prior.sharedCentral=true;
        seen.set(key,grade);
    }
    return result;
}

export function encodeMoundLayout(draft: string, placements: Readonly<Record<number, Mound[]>>) {
    const rows = Object.entries(placements).flatMap(([edge, mounds]) => mounds.map(({ point, radius }) =>
        [edge, Math.round(point[0] * 1000), Math.round(point[1] * 1000), Math.round(radius * 1000)].join(",")));
    return rows.length ? `${draft}|${rows.join(";")}` : draft;
}

export function readMoundLayout(draft: string): Record<number, Mound[]> {
    const placements: Record<number, Mound[]> = {};
    const rows = draft.split("~")[0].split("|")[1];
    for (const row of rows?.split(";") ?? []) {
        const [edge, x, z, radius] = row.split(",").map(Number);
        if (![edge, x, z, radius].every(Number.isFinite) || radius <= 0) continue;
        (placements[edge] ??= []).push({ point: [x / 1000, z / 1000], radius: radius / 1000 });
    }
    return placements;
}

export function encodeAdditionalSubsection(edge: number, grade: EdgeChoice, mounds: readonly Mound[]) {
    const [, width, range] = encodeChoices("", { 0: grade }, 1).slice(1).split(",");
    const rows = mounds.map(({ point, radius }) =>
        [Math.round(point[0] * 1000), Math.round(point[1] * 1000), Math.round(radius * 1000)].join(","));
    return `~${edge},${width},${range}/${rows.join(";")}`;
}

export function readAdditionalSubsections(draft: string): { edge: number; grade: EdgeChoice; mounds: Mound[] }[] {
    const primary = draft.split("~", 1)[0].split(":")[1]?.split("|")[0]?.split(",") ?? [];
    return draft.split("~").slice(1).flatMap(row => {
        const [choice, geometry] = row.split("/");
        if (geometry === undefined) return [];
        const [edge, width, range] = choice.split(",");
        const treatment = primary[Number(edge) * 3] ?? "3";
        const grade = decodeChoices(`${treatment},${width},${range}`, 1)[0];
        const mounds = geometry ? readMoundLayout(`|${geometry.split(";").map(point => `0,${point}`).join(";")}`)[0] ?? [] : [];
        return grade ? [{ edge: Number(edge), grade, mounds }] : [];
    });
}

export function sectionCount(edge: Edge): number {
    return Math.ceil(edge.length / 8);
}

export function sectionLabel(edge: Edge, range: EdgeSection, compact = false): string {
    const spacing = edge.length / sectionCount(edge);
    const length = `${Math.round((range[1] - range[0]) * spacing)} m`;
    return compact ? length : `${length} (from ${Math.round(range[0] * spacing)} to ${Math.round(range[1] * spacing)} m)`;
}

export function sectionEdge(edge: Edge, section?: EdgeSection): Edge | undefined {
    if (!section) return edge;
    const count = sectionCount(edge);
    const [first, last] = section;
    if (first < 0 || first >= last || last > count) return undefined;
    const from = edge.length * (first / count - .5), to = edge.length * (last / count - .5);
    return { ...edge, start: onEdge(edge, from, 0), end: onEdge(edge, to, 0),
        center: onEdge(edge, (from + to) / 2, 0), length: to - from };
}

export function gradingSectionEdge(edge: Edge, choice: EdgeChoice): Edge | undefined {
    if (edge.curve || choice.treatment !== "inward" || !choice.ratio || choice.section) return sectionEdge(edge, choice.section);
    const half = edge.length / 2 - 7;
    return half > 0 ? { ...edge, length: 2 * half, start: onEdge(edge, -half, 0), end: onEdge(edge, half, 0) } : undefined;
}

export function getZones(edges: readonly Edge[], choices: Readonly<Record<number, EdgeChoice>>, cells: readonly SurveyPoint[],
    profiles?: readonly GradeProfile[], mounds?: Readonly<Record<number, Mound[]>>): Zone[] {
    return edges.flatMap(full => {
        const choice = choices[full.curve?.first ?? full.index];
        if (!choice || choice.treatment === "keep") return [];
        const edge = gradingSectionEdge(full, choice);
        if (!edge) return [];
        const halfLength = edge.length / 2 - (edge.curve ? 0 : Math.min(3, edge.length * 0.12));
        const hybrid = choice.treatment === "hybrid";
        const width = hybrid ? choice.width / 2 : choice.width;
        const runs = edgeGradeRuns(full, choice, profiles);
        const fit = hybrid ? measuredHybrid(full, choice, profiles) : undefined;
        const offset = (choice.section?.[0] ?? 0) * full.length / sectionCount(full);
        const segments = Math.max(1, Math.ceil(edge.length / 4));
        const crestLine = fit?.complete ? Array.from({length: segments+1}, (_,i) => {
            const along = halfLength * (2*i/segments - 1);
            return onEdge(edge, along, fit.at(offset + edge.length/2 + along)!.crest);
        }) : undefined;
        const sides: Zone["treatment"][] = choice.treatment === "hybrid" ? ["inward", "outward"] : [choice.treatment];
        return sides.map(treatment => {
            const side = treatment === "outward" ? -(runs?.outerRun ?? width) : treatment === "wall" ? wallReviewDepth : (runs?.innerRun ?? width);
            const points = [onEdge(edge, -halfLength, 0), onEdge(edge, halfLength, 0),
                onEdge(edge, halfLength, side), onEdge(edge, -halfLength, side)];
            const split = choice.receiver === "split-rim" || choice.receiver === "split-interior";
            const insideReceiver = choice.receiver === "interior" || choice.receiver === "rim";
            const placements = treatment === "inward" && choice.ratio ? mounds?.[edge.index] : undefined;
            const receiver = treatment === "inward" && !choice.ratio && (split || insideReceiver)
                ? mapPoint(cells[choice.receiver === "interior" || choice.receiver === "split-interior" ? 1 : 2]) : undefined;
            const destination = treatment === "outward" && (!!choice.ratio || !hybrid || split || !insideReceiver)
                ? onEdge(edge, 0, side * (choice.receiver === "near" ? 0.42 : 0.78)) : receiver;
            return { edge, treatment, halfLength, side, points, receiver, destination, mounds: placements, crestLine,
                dirt: treatment === "outward" && choice.treatment === "outward" };
        });
    });
}

function edgeGradeSamples(edge: Edge, part: Edge, profiles?: readonly GradeProfile[]) {
    const stations = profiles?.filter(sample => sample[0] === edge.index);
    if (!stations?.length) return [];
    const center = (part.center[0] - edge.start[0]) * edge.along[0] + (part.center[1] - edge.start[1]) * edge.along[1];
    const nearest = stations.reduce((best, row) => Math.abs(row[1] - center) < Math.abs(best[1] - center) ? row : best);
    const selected = stations.filter(row => Math.abs(row[1] - center) <= part.length / 2);
    return selected.length ? selected : [nearest];
}

export function surveyedCrossSection(edge: Edge, choice: EdgeChoice, profiles?: readonly GradeProfile[]) {
    const part = gradingSectionEdge(edge, choice);
    const samples = part ? edgeGradeSamples(edge, part, profiles) : [];
    if (samples.length === 0) return undefined;
    const mean = (index: 2 | 3 | 4) => samples.reduce((sum, row) => sum + row[index], 0) / samples.length;
    return { crest: mean(2), rim: mean(3), toe: mean(4) };
}

export function measuredHybrid(edge: Edge, choice: EdgeChoice, profiles?: GradingProfiles) {
    if (choice.treatment !== "hybrid" || !choice.ratio) return;
    const terrain = profiles?.terrain;
    const samples = terrain?.[2][edge.index];
    if (!terrain || !samples?.length) return;
    const count = sectionCount(edge);
    const start = (choice.section?.[0] ?? 0) * edge.length / count;
    const end = (choice.section?.[1] ?? count) * edge.length / count;
    return fitHybridProfiles(samples, start, end, choice.ratio, terrain[3]?.surveyRun ?? 48);
}

export function edgeGradeRuns(edge: Edge, choice: EdgeChoice, profiles?: GradingProfiles,
    riseMethod: "mean" | "maximum" = "mean") {
    if (!choice.ratio || choice.treatment === "keep" || choice.treatment === "wall") return undefined;
    const part = gradingSectionEdge(edge, choice);
    if (!part) return undefined;
    const hybrid = measuredHybrid(edge, choice, profiles);
    if (choice.treatment === "hybrid" && profiles?.terrain) {
        if (!hybrid?.complete) return undefined;
        const middle = (part.center[0] - edge.start[0]) * edge.along[0] + (part.center[1] - edge.start[1]) * edge.along[1];
        const fit = hybrid.at(middle);
        return { innerRun: hybrid.innerRun, outerRun: hybrid.outerRun,
            outerRise: fit ? fit.elevation - fit.crest / choice.ratio : 0, part };
    }
    const samples = edgeGradeSamples(edge, part, profiles);
    if (samples.length === 0) return undefined;
    const rises = samples.map(row => Math.max(1, row[2] - row[4]));
    const terrain = profiles?.terrain;
    const cells = terrain?.[2][edge.index];
    if (choice.treatment === "outward" && cells?.length) {
        const count = sectionCount(edge);
        const fit = outwardCrest(cells, (choice.section?.[0] ?? 0) * edge.length / count,
            (choice.section?.[1] ?? count) * edge.length / count, choice.ratio, terrain?.[3]?.surveyRun ?? 48);
        if (fit) {
            const reach = fit.reach || Math.max(0, fit.rimHeight * choice.ratio);
            const outerRun = riseMethod === "maximum" ? Math.max(reach, Math.max(...rises) * choice.ratio - fit.inset) : reach;
            return { innerRun: 0, outerRun, outerRise: fit.rimHeight, part, outward: fit };
        }
    }
    const rise = riseMethod === "maximum" ? Math.max(...rises) : rises.reduce((sum, height) => sum + height, 0) / rises.length;
    const innerRise = choice.treatment === "hybrid" ? rise / 2 : choice.treatment === "inward" ? rise : 0;
    const outerRise = choice.treatment === "hybrid" ? rise / 2 : choice.treatment === "outward" ? rise : 0;
    return { innerRun: innerRise * choice.ratio, outerRun: outerRise * choice.ratio, outerRise, part };
}

const measuredBalanceCache = new WeakMap<readonly GradeProfile[], WeakMap<Edge, Map<string, ReturnType<typeof measureEdgeBalance>>>>();

export function estimateEdgeBalance(edge: Edge, choice: EdgeChoice, profiles?: GradingProfiles) {
    if (!profiles?.terrain) return measureEdgeBalance(edge, choice, profiles);
    let byEdge = measuredBalanceCache.get(profiles);
    if (!byEdge) {
        byEdge = new WeakMap();
        measuredBalanceCache.set(profiles, byEdge);
    }
    let estimates = byEdge.get(edge);
    if (!estimates) {
        estimates = new Map();
        byEdge.set(edge, estimates);
    }
    const key = `${choice.treatment}/${choice.ratio}/${choice.section?.join("/") ?? ""}`;
    if (estimates.has(key)) return estimates.get(key);
    const estimate = measureEdgeBalance(edge, choice, profiles);
    if (estimates.size >= 128) estimates.delete(estimates.keys().next().value!);
    estimates.set(key, estimate);
    return estimate;
}

function measureEdgeBalance(edge: Edge, choice: EdgeChoice, profiles?: GradingProfiles) {
    const runs = edgeGradeRuns(edge, choice, profiles);
    if (!choice.ratio || !runs) return undefined;
    const { innerRun, outerRun, outerRise, part } = runs;
    const terrain = profiles?.terrain;
    const cells = terrain?.[2][edge.index];
    if (!terrain || !cells?.length || Math.max(innerRun, outerRun) > (terrain[3]?.surveyRun ?? 48))
        return { innerRun, outerRun, cut: 0, fill: 0, surplus: 0, measured: false };
    const [cellArea, heightScale] = terrain;
    const hybrid = measuredHybrid(edge, choice, profiles);
    const center = (part.center[0] - edge.start[0]) * edge.along[0] + (part.center[1] - edge.start[1]) * edge.along[1];
    const halfLength = part.length / 2 - Math.min(3, part.length * .12);
    let cutUnits = 0, fillUnits = 0;
    // Each row is a native height cell with station, signed inset and height relative to the surveyed toe and rim.
    for (const index of terrainSampleOffsets(cells, center - halfLength, center + halfLength)) {
        const station = cells[index], inset = cells[index + 1];
        const endDistance = halfLength - Math.abs(station - center);
        if (endDistance <= 0) continue;
        const taper = Math.min(1, endDistance / 3);
        if (hybrid) {
            const profile = hybrid.at(station);
            if (!profile) continue;
            const change = hybridHeightChange(cells[index + 2], inset, choice.ratio, profile);
            const units = Math.round(change * hybridEndBlend(endDistance, halfLength * 2, change) * heightScale);
            cutUnits += Math.max(0, -units);
            fillUnits += Math.max(0, units);
            continue;
        }
        if (runs.outward && inset >= -.05 && inset <= runs.outward.inset) {
            const fill = outerRise + inset / choice.ratio - cells[index + 2];
            fillUnits += Math.round(Math.max(0, fill) * taper * heightScale);
        }
        if (inset > .05 && inset < innerRun) {
            const depth = Math.max(0, cells[index + 2] - outerRise - inset / choice.ratio);
            cutUnits += Math.round(depth * taper * Math.min(1, (innerRun - inset) / 4) * heightScale);
        }
        if (inset < -.05 && -inset < outerRun) {
            const height = outerRise + inset / choice.ratio - cells[index + 2];
            fillUnits += Math.round(Math.max(0, height) * taper * Math.min(1, (outerRun + inset) / 4) * heightScale);
        }
    }
    const cut = cutUnits * cellArea / heightScale, fill = fillUnits * cellArea / heightScale;
    return { innerRun, outerRun, cut, fill, surplus: Math.max(0, cut - fill), measured: true };
}

export function readGradeTerrain(raw: string): GradeTerrain | undefined {
    if (!raw) return;
    try {
        const value = JSON.parse(raw) as GradeTerrain;
        if (Array.isArray(value) && (value.length === 3 || value.length === 4) &&
            value[0] > 0 && value[1] > 0 && Array.isArray(value[2]))
            return value;
    } catch { return; }
}

export const gradeLabel = (ratio: number) => `1:${ratio} (${Number((100 / ratio).toFixed(1))}%)`;

export function slopeOutsideSurvey(outline: readonly MapPoint[], zones: readonly Zone[], surveyRun = 48): string {
    for (const zone of zones) {
        if (Math.abs(zone.side) > surveyRun) return `The required horizontal run exceeds the ${surveyRun} m terrain survey.`;
        const count = Math.max(1, Math.ceil(zone.halfLength / 4));
        for (let i = 0; i <= count; i++) {
            const station = zone.halfLength * (2 * i / count - 1);
            for (const depth of [.15, .5, 1]) {
                const [x, z] = onEdge(zone.edge, station, zone.side * depth);
                if (inside(outline, x, z) !== (zone.side > 0)) return zone.side > 0
                    ? "The inward run would cross another landfill edge."
                    : "The outward run would cross back into the landfill outline.";
            }
        }
    }
    return "";
}

export function getBounds(points: readonly MapPoint[]) {
    const xs = points.map(p => p[0]), zs = points.map(p => p[1]);
    return { minX: Math.min(...xs), maxX: Math.max(...xs), minZ: Math.min(...zs), maxZ: Math.max(...zs) };
}

export function inside(outline: readonly MapPoint[], x: number, z: number) {
    let hit = false;
    let [previousX, previousZ] = outline[outline.length - 1];
    for (const [nextX, nextZ] of outline) {
        if ((previousZ > z) !== (nextZ > z) && x < previousX + (nextX - previousX) * (z - previousZ) / (nextZ - previousZ))
            hit = !hit;
        [previousX, previousZ] = [nextX, nextZ];
    }
    return hit;
}

function inZone(zone: Zone, x: number, z: number) {
    const { edge, side, halfLength } = zone;
    const dx = x - edge.center[0], dz = z - edge.center[1];
    const across = dx * edge.inward[0] + dz * edge.inward[1];
    return across >= 0 && across <= side && Math.abs(dx * edge.along[0] + dz * edge.along[1]) <= halfLength;
}

export function draftScreen(outline: readonly MapPoint[], zones: readonly Zone[], recordedReceiver?: MapPoint) {
    const bounds = getBounds(outline);
    const width = bounds.maxX - bounds.minX, height = bounds.maxZ - bounds.minZ;
    const interiorZones = zones.filter(zone => zone.side > 0);
    const receivingGroups = new Map<string, { point: MapPoint; edges: number; radius?: number }>();
    const addReceiver = (point: MapPoint, proposed: boolean, radius?: number) => {
        const key = point.join(",");
        const group = receivingGroups.get(key) ?? { point, edges: 0, radius };
        group.edges += proposed ? 1 : 0;
        receivingGroups.set(key, group);
    };
    if (recordedReceiver) addReceiver(recordedReceiver, false);
    for (const zone of zones) {
        if (zone.receiver) addReceiver(zone.receiver, true);
        for (const mound of zone.mounds ?? []) addReceiver(mound.point, true, mound.radius);
    }
    const receivers = Array.from(receivingGroups.values());
    const sharedReceivers = receivers.filter(group => group.edges > 1).length;
    let samples = 0, review = 0, overlaps = 0;
    for (let row = 0; row < gridSize; row++) {
        const z = bounds.minZ + height * (row + 0.5) / gridSize;
        for (let col = 0; col < gridSize; col++) {
            const x = bounds.minX + width * (col + 0.5) / gridSize;
            if (!inside(outline, x, z)) continue;
            samples++;
            let hits = 0;
            for (const zone of interiorZones) if (inZone(zone, x, z)) hits++;
            for (const { point, radius = receiverRadius } of receivers) {
                const dx = x - point[0], dz = z - point[1];
                if (dx * dx + dz * dz <= radius * radius) hits++;
            }
            if (hits > 0) review++;
            if (hits > 1) overlaps++;
        }
    }
    const enoughDetail = samples >= 80 && (review > 0 || (interiorZones.length === 0 && receivers.length === 0));
    return { outsideReview: enoughDetail ? (samples - review) / samples : undefined, overlaps: overlaps > 0,
        sharedReceivers, receivers };
}
