import { edgeGradeRuns, getBounds, getZones, inside, mapPoint, ratios, receiverRadius, sectionCount, slopeOutsideSurvey } from "./landfill-grading-draft-model";
import type { Edge, EdgeChoice, EdgeSection, GradeProfile, GradingProfiles, MapPoint, SurveyPoint } from "./landfill-grading-draft-model";

export const platLayers = [
    { name: "Other buildings", color: "#e4bfab" }, { name: "Other service buildings", color: "#f37280" },
    { name: "Roads", color: "#ffe084" }, { name: "Other networks", color: "#d4a0fb" },
    { name: "Utilities", color: "#e3c4ff" }, { name: "Zoned land", color: "#a2d283" },
    { name: "Water", color: "#64bddb" }, { name: "Other parcels", color: "#c4ac91" },
    { name: "Unpurchased tiles", color: "#ff9aba" }, { name: "Landfill fences", color: "#f0ed96" },
    { name: "Protected fences", color: "#b4e6ef" },
    { name: "Paths and site access", color: "#f7b5ed" },
    { name: "Zoned buildings", color: "#f5a26d" },
    { name: "Landfill main building", color: "#f5593d" },
    { name: "Landfill extensions", color: "#ff8e58" },
    { name: "Other garbage facilities", color: "#f393ac" },
    { name: "Parks", color: "#9ceb7b" },
    { name: "Other spaces and areas", color: "#eda9a4" },
    { name: "Surfaces", color: "#b1a6ed" },
    { name: "Standalone fences", color: "#73bfeb" },
];

const siteFenceLayer = 9;

export enum PlatClearance { Protected, BuildingOwned, SelectedPerimeter, StandaloneFence, StandalonePath, StandaloneSurface }
export type PlatFeature = { kind: number; minX: number; minZ: number; maxX: number; maxZ: number; name: string;
    polygon?: MapPoint[]; clearance?: PlatClearance; terrainBlendWidth?: number; farmKey?: string };
export type SurveyBounds = { minX: number; minZ: number; maxX: number; maxZ: number };
type FeatureRow = [number, number, number, number, number, string, (MapPoint[] | null)?, PlatClearance?, number?, string?];

export function readPlatSurvey(raw: string): { features: PlatFeature[]; bounds?: SurveyBounds; frontageEdges?: number[] } | undefined {
    try {
        const payload = JSON.parse(raw) as FeatureRow[] | {
            bounds: [number, number, number, number]; features: FeatureRow[]; frontageEdges?: number[];
        };
        const rows = Array.isArray(payload) ? payload : payload.features;
        // The survey sends above and unspecified surfaces separately. They share one display layer.
        const features = rows.map(([surveyKind, minX, minZ, maxX, maxZ, name, polygon, clearance, terrainBlendWidth, farmKey]) => {
            const kind = surveyKind === 19 || surveyKind === 20 ? surveyKind - 1 : surveyKind;
            return { kind, minX, minZ, maxX, maxZ, name: decodeURIComponent(name), polygon: polygon ?? undefined, clearance, farmKey,
                terrainBlendWidth: Number.isFinite(terrainBlendWidth) ? terrainBlendWidth : undefined };
        })
            .filter(feature => !!platLayers[feature.kind]);
        if (Array.isArray(payload)) return { features };
        const [minX, minZ, maxX, maxZ] = payload.bounds;
        if (![minX, minZ, maxX, maxZ].every(Number.isFinite) || minX >= maxX || minZ >= maxZ) return undefined;
        const frontageEdges = payload.frontageEdges?.filter(edge => Number.isInteger(edge) && edge >= 0);
        return { features, bounds: { minX, minZ, maxX, maxZ }, frontageEdges };
    } catch { return undefined; }
}

export function clearsWithGrading(feature: PlatFeature): boolean {
    return feature.clearance === PlatClearance.StandaloneSurface ||
        feature.kind === siteFenceLayer && feature.clearance === PlatClearance.SelectedPerimeter;
}

export function platClearanceDescription(feature: PlatFeature): string {
    if (feature.clearance === PlatClearance.SelectedPerimeter && feature.kind === siteFenceLayer) return "Planned automatic clearance where this stock perimeter fence intersects the grading work area.";
    switch (feature.clearance) {
        case PlatClearance.BuildingOwned: return "Building-owned. Protected during grading.";
        case PlatClearance.StandaloneFence: return "Standalone fence. Protected unless the player opts into clearing it.";
        case PlatClearance.StandalonePath: return "Standalone path. Recheck access before planning any removal.";
        case PlatClearance.StandaloneSurface: return "Standalone surface. Eligible for review before clearing.";
        default: return "Protected during grading.";
    }
}

export function platFeatureName(feature: PlatFeature): string {
    const category = platLayers[feature.kind].name;
    return feature.name ? `${category} / ${feature.name}` : category;
}

export function platPaths(features: readonly PlatFeature[]): string[] {
    const paths: string[][] = platLayers.map(() => []);
    for (const f of features) {
        paths[f.kind]?.push(f.polygon ? `M${f.polygon.map(([x, z]) => `${x},${-z}`).join("L")}Z` :
            `M${f.minX},${-f.maxZ}H${f.maxX}V${-f.minZ}H${f.minX}Z`);
    }
    return paths.map(path => path.join(""));
}

function footprintAxes(polygon: readonly MapPoint[], axes: readonly MapPoint[]) {
    return axes.map(([x, z]) => {
        const projected = polygon.map(([a, b]) => a * x + b * z);
        return { x, z, low: Math.min(...projected), high: Math.max(...projected) };
    });
}

function polygonAxes(polygon: readonly MapPoint[]): MapPoint[] {
    return polygon.flatMap(([x, z], index) => {
        const [a, b] = polygon[(index + 1) % polygon.length];
        const dx = a - x, dz = b - z, length = Math.hypot(dx, dz);
        return length < .01 ? [] : [[-dz / length, dx / length] as MapPoint];
    });
}

function intersectsCircle(polygon: readonly MapPoint[], point: MapPoint, radius = receiverRadius) {
    let signs = 0;
    for (let index = 0; index < polygon.length; index++) {
        const [x, z] = polygon[index], [a, b] = polygon[(index + 1) % polygon.length];
        const dx = a - x, dz = b - z, rx = point[0] - x, rz = point[1] - z;
        const t = Math.max(0, Math.min(1, (rx * dx + rz * dz) / Math.max(0.00001, dx * dx + dz * dz)));
        if ((rx - dx * t) ** 2 + (rz - dz * t) ** 2 < radius ** 2) return true;
        signs |= dx * rz - dz * rx < 0 ? 1 : 2;
    }
    return signs !== 3;
}

function hitsReceiver(feature: PlatFeature, point: MapPoint, radius = receiverRadius) {
    const [x, z] = point;
    const nearX = Math.min(feature.maxX, Math.max(x, feature.minX));
    const nearZ = Math.min(feature.maxZ, Math.max(z, feature.minZ));
    return (nearX - x) ** 2 + (nearZ - z) ** 2 < radius ** 2 && (!feature.polygon || intersectsCircle(feature.polygon, point, radius));
}

export function buildingClearance(feature: PlatFeature, step: readonly number[]) {
    return Math.max(4, feature.terrainBlendWidth ?? 0) + Math.hypot(step[0], step[1]) / 2;
}

export function hybridBuildingConflict(edge: Edge, section: EdgeSection, features: readonly PlatFeature[], step: readonly number[]) {
    const spacing = edge.length / sectionCount(edge);
    const start = section[0] * spacing, end = section[1] * spacing;
    const count = Math.max(1, Math.ceil((end-start) / 2));
    for (const building of features) {
        if (building.kind !== 13) continue;
        const radius = buildingClearance(building, step);
        for (let n = 0; n <= count; n++) {
            const station = start + (end-start) * n/count;
            if (hitsReceiver(building, [edge.start[0]+station*edge.along[0], edge.start[1]+station*edge.along[1]], radius))
                return `${building.name} needs ${radius.toFixed(1)} m of ground clearance near ${station.toFixed(1)} m along the edge.`;
        }
    }
    return "";
}

// A rail does not edit the terrain blend. Match the native footprint probe.
export function fenceHitsPlat(point: MapPoint, feature: PlatFeature) {
    if (clearsWithGrading(feature)) return false;
    const exactSite = feature.kind === 13 && (feature.polygon?.length ?? 0) >= 3;
    return hitsReceiver(feature, point, .5 + (exactSite ? 0 : Math.max(4, feature.terrainBlendWidth ?? 0)));
}

export function moundHitsPlat(point: MapPoint, radius: number, features: readonly PlatFeature[], setback = 0): boolean {
    return features.some(feature => !clearsWithGrading(feature) &&
        hitsReceiver(feature, point, radius + Math.max(setback, feature.terrainBlendWidth ?? 0)));
}

export function platBlockers(edge: Edge, choice: EdgeChoice, cells: readonly SurveyPoint[], features: readonly PlatFeature[],
    profiles?: readonly GradeProfile[]): PlatFeature[] {
    const zones = getZones([edge], { [edge.index]: choice }, cells, profiles).map(zone =>
        ({ receiver: zone.receiver, points: zone.points, bounds: getBounds(zone.points), axes: footprintAxes(zone.points, [edge.along, edge.inward]) }));
    if (!zones.length) return [];
    return features.filter(feature => !clearsWithGrading(feature) && zones.some(zone => {
        const bounds = zone.bounds;
        const broadOverlap = feature.minX < bounds.maxX && bounds.minX < feature.maxX &&
            feature.minZ < bounds.maxZ && bounds.minZ < feature.maxZ && zone.axes.every(({ x, z, low, high }) => {
            const min = (x < 0 ? feature.maxX : feature.minX) * x + (z < 0 ? feature.maxZ : feature.minZ) * z;
            const max = (x < 0 ? feature.minX : feature.maxX) * x + (z < 0 ? feature.minZ : feature.maxZ) * z;
            return low < max && min < high;
        });
        const polygon = feature.polygon;
        if (broadOverlap && (!polygon || zone.axes.concat(footprintAxes(zone.points, [[1, 0], [0, 1], ...polygonAxes(polygon)])).every(({ x, z, low, high }) => {
            const projected = polygon.map(([a, b]) => a * x + b * z);
            return low < Math.max(...projected) - .01 && Math.min(...projected) < high - .01;
        }))) return true;
        return zone.receiver ? hitsReceiver(feature, zone.receiver) : false;
    }));
}

export function clipAcross(points: readonly MapPoint[], limit: number, direction: number): MapPoint[] {
    const result: MapPoint[] = [];
    if (!points.length) return result;
    let previous = points[points.length - 1];
    for (const next of points) {
        const a = (previous[1] - limit) * direction, b = (next[1] - limit) * direction;
        if ((a >= 0) !== (b >= 0)) result.push([previous[0] + a / (a - b) * (next[0] - previous[0]), limit]);
        if (b >= 0) result.push(next);
        previous = next;
    }
    return result;
}

export function platClearSections(edge: Edge, choice: EdgeChoice, cells: readonly SurveyPoint[],
    fullBlockers: readonly PlatFeature[], features: readonly PlatFeature[], rejectedBy?: Set<PlatFeature>,
    profiles?: readonly GradeProfile[], cornerSetback = 0): EdgeSection[] {
    if (!fullBlockers.length) return [];
    const zones = getZones([edge], { [edge.index]: { ...choice, section: undefined } }, cells, profiles);
    const intervals: [number, number][] = [];
    for (const feature of fullBlockers) {
        const boundary: MapPoint[] = feature.polygon ?? [[feature.minX, feature.minZ], [feature.maxX, feature.minZ],
            [feature.maxX, feature.maxZ], [feature.minX, feature.maxZ]];
        const local: MapPoint[] = boundary.map(([x, z]) => {
            const dx = x - edge.start[0], dz = z - edge.start[1];
            return [dx * edge.along[0] + dz * edge.along[1], dx * edge.inward[0] + dz * edge.inward[1]];
        });
        for (const zone of zones) {
            if (zone.receiver && hitsReceiver(feature, zone.receiver)) return [];
            const points = clipAcross(clipAcross(local, Math.min(0, zone.side) + .005, 1), Math.max(0, zone.side) - .005, -1);
            if (!points.length) continue;
            const along = points.map(p => p[0]);
            const fenceClearance = choice.treatment === "outward" || choice.treatment === "hybrid"
                ? .5 + Math.max(4, feature.terrainBlendWidth ?? 0) : 0;
            const start = Math.max(0, Math.min(...along) - fenceClearance);
            const end = Math.min(edge.length, Math.max(...along) + fenceClearance);
            if (end > start) intervals.push([start, end]);
        }
    }
    const count = sectionCount(edge), spacing = edge.length / count;
    if (count >= 512 || !intervals.length) return [];
    const clear: EdgeSection[] = [];
    const add = (start: number, end: number) => {
        start = Math.max(start, cornerSetback);
        end = Math.min(end, edge.length - cornerSetback);
        const from = Math.ceil((start - .001) / spacing), to = Math.floor((end + .001) / spacing);
        if (to <= from) return;
        const blockers = platBlockers(edge, { ...choice, section: [from, to] }, cells, features, profiles);
        if (!blockers.length) clear.push([from, to]);
        else if (rejectedBy) for (const feature of blockers) rejectedBy.add(feature);
    };
    let to = 0;
    for (const [blockedStart, blockedEnd] of intervals.sort((a, b) => a[0] - b[0])) {
        if (blockedStart > to) add(to, blockedStart);
        to = Math.max(to, blockedEnd);
    }
    add(to, edge.length);
    return clear.sort((a, b) => (b[1] - b[0]) - (a[1] - a[0]) || a[0] - b[0]);
}

export function platSubsectionGaps(edge: Edge, grades: readonly EdgeChoice[], profiles: readonly GradeProfile[] | undefined,
    features: readonly PlatFeature[], bounds: SurveyBounds) {
    const spacing = edge.length / sectionCount(edge);
    const sections = grades.flatMap(grade => {
        if (!grade.section || (grade.treatment !== "outward" && grade.treatment !== "hybrid")) return [];
        const runs = edgeGradeRuns(edge, grade, profiles);
        if (!runs?.outerRun) return [];
        const endMargin = Math.min(3, runs.part.length * .12) / spacing;
        return [{ section: grade.section, from: grade.section[0] + endMargin, to: grade.section[1] - endMargin,
            run: runs.outerRun, grade }];
    }).sort((a, b) => a.section[0] - b.section[0]);
    const at = (station: number, inset: number): MapPoint => [
        edge.start[0] + station * spacing * edge.along[0] + inset * edge.inward[0],
        edge.start[1] + station * spacing * edge.along[1] + inset * edge.inward[1],
    ];
    const clear = (from: MapPoint, to: MapPoint) => {
        const steps = Math.max(1, Math.ceil(Math.hypot(to[0] - from[0], to[1] - from[1])));
        const nearby = features.filter(feature => {
            const margin = .5 + Math.max(4, feature.terrainBlendWidth ?? 0);
            return feature.minX <= Math.max(from[0], to[0]) + margin && feature.maxX >= Math.min(from[0], to[0]) - margin &&
                feature.minZ <= Math.max(from[1], to[1]) + margin && feature.maxZ >= Math.min(from[1], to[1]) - margin;
        });
        for (let i = 0; i <= steps; i++) {
            const t = i / steps;
            const point: MapPoint = [from[0] + (to[0] - from[0]) * t, from[1] + (to[1] - from[1]) * t];
            if (point[0] < bounds.minX || point[0] > bounds.maxX || point[1] < bounds.minZ || point[1] > bounds.maxZ ||
                nearby.some(feature => fenceHitsPlat(point, feature))) return false;
        }
        return true;
    };
    return sections.slice(1).flatMap((right, index) => {
        const left = sections[index];
        if (right.section[0] <= left.section[1]) return [];
        const range: EdgeSection = [left.to, right.from];
        const obstacles = new Set([left.grade, right.grade].flatMap(grade =>
            platBlockers(edge, { ...grade, section: range }, [], features, profiles).map(platFeatureName)));
        const fence = [at(range[0], -left.run), at(range[0], 0), at(range[1], 0), at(range[1], -right.run)];
        return [{ range, obstacles: [...obstacles],
            fence: fence.slice(1).every((point, station) => clear(fence[station], point)) ? fence : [] }];
    });
}

export function* sampleRecommendedPlatGrade(edges: readonly Edge[], outline: readonly MapPoint[], cells: readonly SurveyPoint[],
    features: readonly PlatFeature[], profiles?: GradingProfiles,
    qualifies?: (edge: Edge, choice: EdgeChoice, zones: ReturnType<typeof getZones>) => Generator<void, boolean>): Generator<void, { edge: number; choice: EdgeChoice } | undefined> {
    const ranked = [...edges].sort((a, b) => b.length - a.length || a.index - b.index);
    const attempts: EdgeChoice[] = profiles?.length ? [...ratios].reverse().flatMap(ratio => [
        { treatment: "inward", width: 16, receiver: "interior", ratio } as EdgeChoice,
        { treatment: "outward", width: 16, receiver: "near", ratio } as EdgeChoice,
    ]) : [
        { treatment: "inward", width: 16, receiver: "interior" },
        { treatment: "inward", width: 16, receiver: "rim" },
        { treatment: "inward", width: 8, receiver: "interior" },
        { treatment: "inward", width: 8, receiver: "rim" },
        { treatment: "outward", width: 16, receiver: "near" },
        { treatment: "outward", width: 8, receiver: "near" },
    ];
    const eligible = ranked.filter(edge => edge.length >= 16);
    const interior = mapPoint(cells[1]), rim = mapPoint(cells[2]);
    const receivers = new Set(features.filter(feature => hitsReceiver(feature, interior) || hitsReceiver(feature, rim)));
    const localFeatures = new Map<number, PlatFeature[]>();
    const surveyRun = profiles?.terrain?.[3]?.surveyRun ?? 48;
    for (const requested of attempts) {
        let best: { edge: number; choice: EdgeChoice; length: number } | undefined;
        for (const edge of eligible) {
            yield;
            if (best && edge.length <= best.length) break;
            let nearby = localFeatures.get(edge.index);
            if (!nearby) {
                const margin = profiles?.length ? surveyRun : 16;
                const minX = Math.min(edge.start[0], edge.end[0]) - margin, maxX = Math.max(edge.start[0], edge.end[0]) + margin;
                const minZ = Math.min(edge.start[1], edge.end[1]) - margin, maxZ = Math.max(edge.start[1], edge.end[1]) + margin;
                nearby = features.filter(feature => receivers.has(feature) ||
                    (feature.minX <= maxX && feature.maxX >= minX && feature.minZ <= maxZ && feature.maxZ >= minZ));
                localFeatures.set(edge.index, nearby);
            }
            const blocked = platBlockers(edge, requested, cells, nearby, profiles);
            const sections = blocked.length
                ? requested.treatment === "inward" ? [] : platClearSections(edge, requested, cells, blocked, nearby, undefined, profiles)
                : [undefined];
            for (const section of sections) {
                const length = section ? (section[1] - section[0]) * edge.length / sectionCount(edge) : edge.length;
                if (length < 16 || (best && length <= best.length)) continue;
                const choice = { ...requested, section };
                const zones = getZones([edge], { [edge.index]: choice }, cells, profiles);
                if (choice.ratio && (slopeOutsideSurvey(outline, zones, surveyRun) ||
                    platBlockers(edge, choice, cells, nearby, profiles).length)) continue;
                const [zone] = zones;
                const count = Math.ceil(2 * zone.halfLength / 8);
                const isInside = zone.side > 0;
                let fits = true;
                for (let index = 0; index <= count && fits; index++) {
                    const run = -zone.halfLength + index * (2 * zone.halfLength / count);
                    const [x, z] = zone.edge.center;
                    for (const depth of [.1, .5, 1]) {
                        const inset = zone.side * depth;
                        if (inside(outline, x + run * edge.along[0] + inset * edge.inward[0],
                            z + run * edge.along[1] + inset * edge.inward[1]) !== isInside) { fits = false; break; }
                    }
                }
                if (fits && (!qualifies || (yield* qualifies(edge, choice, zones)))) best = { edge: edge.index, choice, length };
            }
        }
        if (best) return { edge: best.edge, choice: best.choice };
    }
    return undefined;
}
