import { edgeGradeRuns, estimateEdgeBalance, inside, measuredHybrid, sectionEdge } from "./landfill-grading-draft-model";
import type { Edge, EdgeChoice, GradingProfiles, MapPoint } from "./landfill-grading-draft-model";
import { measureGradingDistances } from "./landfill-corner-reserve";
import { exteriorCornerShape, fitExteriorCorner } from "./landfill-exterior-corner";
import type { ExteriorTransitionPlan } from "./landfill-exterior-corner";
import { moundHitsPlat, PlatClearance, platBlockers, platFeatureName } from "./landfill-plat-survey";
import type { PlatFeature, SurveyBounds } from "./landfill-plat-survey";

const minimumBodyLength = 6; // 3 m of blending at each end of the graded body.
const precision = .01;
const dot = (a: MapPoint, b: MapPoint) => a[0] * b[0] + a[1] * b[1];
const cross = (a: MapPoint, b: MapPoint) => a[0] * b[1] - a[1] * b[0];
const subtract = (a: MapPoint, b: MapPoint): MapPoint => [a[0] - b[0], a[1] - b[1]];

export type GradingDistanceCheck = {
    label: string;
    required: number;
    available?: number;
    limit: string;
    feature?: PlatFeature;
    station?: number;
};

export const distanceCheckFails = (check: GradingDistanceCheck) =>
    check.available !== undefined && check.required > check.available + precision;

function rectangle(minX: number, minZ: number, maxX: number, maxZ: number): MapPoint[] {
    return [[minX, minZ], [maxX, minZ], [maxX, maxZ], [minX, maxZ]];
}

function rayDistance(origin: MapPoint, direction: MapPoint, polygon: readonly MapPoint[], includeOrigin = false) {
    if (includeOrigin && inside(polygon, ...origin)) return 0;
    let nearest = Infinity;
    for (let i = 0; i < polygon.length; i++) {
        const start = polygon[i], segment = subtract(polygon[(i + 1) % polygon.length], start);
        const slope = cross(direction, segment);
        if (Math.abs(slope) < 1e-7) continue;
        const offset = subtract(start, origin);
        const metres = cross(offset, segment) / slope, fraction = cross(offset, direction) / slope;
        if (metres >= (includeOrigin ? -precision : precision) && fraction >= -1e-7 && fraction <= 1 + 1e-7)
            nearest = Math.min(nearest, Math.max(0, metres));
    }
    return nearest;
}

function outsideClearance(edge: Edge, first: number, last: number, required: number, outline: readonly MapPoint[],
    surveyRun: number, features?: readonly PlatFeature[], bounds?: SurveyBounds): GradingDistanceCheck {
    const label = "Outward run";
    if (!features || !bounds) return { label, required, limit: "Conduct a plat survey for outward clearance." };
    const box = rectangle(bounds.minX, bounds.minZ, bounds.maxX, bounds.maxZ);
    const direction: MapPoint = [-edge.inward[0], -edge.inward[1]];
    const pointAt = (station: number, distance = 0): MapPoint => [
        edge.start[0] + station * edge.along[0] + distance * direction[0],
        edge.start[1] + station * edge.along[1] + distance * direction[1],
    ];
    const footprint = [pointAt(first), pointAt(last), pointAt(first, surveyRun), pointAt(last, surveyRun)];
    const lowX = Math.min(...footprint.map(point => point[0])), highX = Math.max(...footprint.map(point => point[0]));
    const lowZ = Math.min(...footprint.map(point => point[1])), highZ = Math.max(...footprint.map(point => point[1]));
    const nearby = features.filter(feature => feature.clearance !== PlatClearance.SelectedPerimeter &&
        feature.clearance !== PlatClearance.StandaloneSurface &&
        feature.minX <= highX && feature.maxX >= lowX && feature.minZ <= highZ && feature.maxZ >= lowZ);
    const cuts = nearby.map(feature => ({ feature,
        points: feature.polygon ?? rectangle(feature.minX, feature.minZ, feature.maxX, feature.maxZ) }));
    const count = Math.max(1, Math.ceil((last - first) / 8));
    let best: GradingDistanceCheck = { label, required, available: surveyRun, limit: `${surveyRun} m terrain survey limit.` };
    for (let i = 0; i < count; i++) {
        const station = first + (last - first) * (i + .5) / count;
        const origin = pointAt(station);
        const consider = (available: number, limit: string, feature?: PlatFeature) => {
            if (available < best.available!) best = { label, required, available, limit, feature, station };
        };
        const inSurvey = origin[0] >= bounds.minX && origin[0] <= bounds.maxX &&
            origin[1] >= bounds.minZ && origin[1] <= bounds.maxZ;
        consider(inSurvey ? rayDistance(origin, direction, box) : 0, "Surveyed boundary.");
        consider(rayDistance(origin, direction, outline), "The outward strip reaches the landfill outline again.");
        for (const { feature, points } of cuts) {
            const available = rayDistance(origin, direction, points, true);
            if (available < best.available!) consider(available, platFeatureName(feature), feature);
        }
    }
    return best;
}

type ScreenedExteriorTransition = ExteriorTransitionPlan & {
    edges: readonly [number, number];
    obstacles: readonly string[];
};

function reviewExteriorTransitions(edges: readonly Edge[], choices: Readonly<Partial<Record<number, EdgeChoice>>>,
    corners: ReturnType<typeof measureGradingDistances>["corners"], profiles?: GradingProfiles,
    features?: readonly PlatFeature[], bounds?: SurveyBounds): ScreenedExteriorTransition[] {
    if (!profiles || !features || !bounds) return [];
    const surveyRun = profiles.terrain?.[3]?.surveyRun ?? 48;
    const cellSize = profiles.terrain?.[3]?.step?.reduce((max, step) => Math.max(max, step), 0) || 3.5;
    return edges.flatMap<ScreenedExteriorTransition>((edge, index) => {
        const pair = corners.pairs[index], reserve = corners.reservations[index];
        const material = pair?.exteriorMaterial;
        if (!material || !reserve) return [];
        const before = edges[(index + edges.length - 1) % edges.length];
        const banks = [before, edge] as const;
        const treatments = [pair.first, pair.second];
        const active = treatments.map(treatment => treatment === "outward" || treatment === "hybrid");
        const ratios = banks.map((bank, i) => active[i] ? choices[bank.index]?.ratio ?? 2 : 2);
        const ends = banks.map((bank, i) => {
            const station = i === 0 ? bank.length : 0;
            return profiles.reduce<GradingProfiles[number] | undefined>((nearest, row) =>
                row[0] === bank.index && (!nearest || Math.abs(row[1] - station) < Math.abs(nearest[1] - station)) ? row : nearest, undefined);
        });
        const hybrids = banks.map((bank, i) => treatments[i] === "hybrid" && choices[bank.index]
            ? measuredHybrid(bank, choices[bank.index]!, profiles)?.at(i === 0 ? Math.max(0, bank.length - .01) : 0) : undefined);
        if (profiles.terrain && treatments.some((treatment, i) => treatment === "hybrid" && !hybrids[i])) return [];
        const rises = ends.map((profile, i) => profile && active[i]
            ? Math.max(1, profile[2] - profile[4]) * (treatments[i] === "hybrid" ? .5 : 1) : 0);
        if (ends.some((end, i) => active[i] && !end)) return [];
        const runs = rises.map((rise, i) => {
            const hybrid = hybrids[i];
            return hybrid ? hybrid.reach - hybrid.crest : rise * ratios[i];
        });
        const normal = (bank: Edge): MapPoint => [-bank.inward[0], -bank.inward[1]];
        const origin = edge.start;
        const groundHeight = profiles.terrain?.[3]?.cornerHeights[index] ?? 0;
        const rimHeights = [0, 1].map(i => {
            const profile = ends[i];
            const hybrid = hybrids[i];
            return profile && active[i] ? profile[4] + (hybrid ? hybrid.elevation - hybrid.crest / ratios[i] : rises[i]) : groundHeight;
        }) as [number, number];
        const shape = exteriorCornerShape(origin, rimHeights,
            normal(before), normal(edge), [runs[0], runs[1]], [ratios[0], ratios[1]], reserve.angle, surveyRun);
        const reach = shape?.limit ?? Math.min(surveyRun, Math.max(...runs));
        const radius = Math.max(cellSize / 2, reach * Math.PI / 32);
        const inReach = (feature: PlatFeature, minX: number, minZ: number, maxX: number, maxZ: number, width: number) => {
            const padding = width + Math.max(4, feature.terrainBlendWidth ?? 0);
            return feature.minX <= maxX + padding && feature.maxX >= minX - padding &&
                feature.minZ <= maxZ + padding && feature.maxZ >= minZ - padding;
        };
        const nearby = features.filter(feature => inReach(feature, origin[0] - reach, origin[1] - reach,
            origin[0] + reach, origin[1] + reach, radius));
        const obstruction = (point: MapPoint, width: number, nearbyFeatures: readonly PlatFeature[]) => {
            if (point[0] < bounds.minX || point[0] > bounds.maxX || point[1] < bounds.minZ || point[1] > bounds.maxZ)
                return "Survey boundary";
            const hit = nearbyFeatures.find(feature => moundHitsPlat(point, width, [feature], 4));
            return hit ? platFeatureName(hit) : undefined;
        };
        const fit = shape ? fitExteriorCorner(shape, (direction, requested) => {
            const stations = Math.ceil(requested * 2);
            for (let i = 0; i <= stations; i++) {
                const distance = requested * i / stations;
                const point: MapPoint = [origin[0] + direction[0] * distance, origin[1] + direction[1] * distance];
                const available = i === 0 ? 0 : requested * (i - 1) / stations;
                const obstacle = obstruction(point, radius, nearby);
                if (obstacle) return { available, obstacle };
            }
            return { available: requested };
        }, cellSize) : {
            status: "as-is" as const, shape: undefined, proposed: [runs[0], runs[1]] as const, runs: [0, 0] as const,
            obstacles: [reserve.angle >= 180 ? "Re-entrant corner" : "Exterior run exceeds the surveyed shape"],
        };
        const tieIns = banks.map((bank, i) => {
            if (!active[i]) return { required: 0, available: 0 };
            const choice = choices[bank.index]!;
            const part = sectionEdge(bank, choice.section);
            const oppositeReserve = i === 0 ? corners.starts[bank.index] ?? 0 : corners.ends[bank.index] ?? 0;
            const shortenedBy = fit.proposed[i] - fit.runs[i];
            return {
                required: Math.max(reserve.required[i], shortenedBy + minimumBodyLength / 2),
                available: Math.max(0, (part?.length ?? 0) - oppositeReserve - minimumBodyLength),
            };
        });
        const needsDifferentSections = tieIns.some(tie => tie.required > tie.available + precision);
        const shoulderEnd = (bank: Edge, i: number, required: number): MapPoint => {
            const station = required * (i === 0 ? -1 : 1);
            const outer = edgeGradeRuns(bank, choices[bank.index]!, profiles)?.outerRun ?? runs[i];
            return [origin[0] + bank.along[0] * station - bank.inward[0] * outer,
                origin[1] + bank.along[1] * station - bank.inward[1] * outer];
        };
        const fan: MapPoint[] = [];
        if (fit.shape && !needsDifferentSections) {
            for (let i = 0; i <= 16; i++) {
                const { direction, run } = fit.shape.ray(i / 16);
                fan.push([origin[0] + direction[0] * run, origin[1] + direction[1] * run]);
            }
        }
        const surface = fan.length ? [origin, ...fan.filter(point => point[0] !== origin[0] || point[1] !== origin[1])] : [];
        const fence = [...fan];
        if (fan.length) {
            for (const [i, bank] of banks.entries()) {
                const choice = choices[bank.index];
                if (!active[i] || !choice) continue;
                const foot = shoulderEnd(bank, i, tieIns[i].required);
                if (i === 0) fence.unshift(foot);
                else fence.push(foot);
            }
        }
        const fenceObstruction = (route: readonly MapPoint[]) => {
            for (let i = 1; i < route.length; i++) {
                const [x, z] = route[i - 1], [toX, toZ] = route[i];
                const length = Math.hypot(toX - x, toZ - z);
                const samples = Math.max(1, Math.ceil(length / Math.min(1, cellSize / 2)));
                const width = .5;
                const candidates = features.filter(feature => inReach(feature, Math.min(x, toX), Math.min(z, toZ),
                    Math.max(x, toX), Math.max(z, toZ), width));
                for (let at = 0; at <= samples; at++) {
                    const t = at / samples;
                    const hit = obstruction([x + (toX - x) * t, z + (toZ - z) * t], width, candidates);
                    if (hit) return hit;
                }
            }
        };
        const fenceHit = fenceObstruction(fence);
        const fallbackTieIns = tieIns.map((tie, i) => ({ ...tie,
            required: Math.max(reserve.required[i], minimumBodyLength / 2) }));
        const fallbackFits = fallbackTieIns.every(tie => tie.available + precision >= tie.required);
        const fallback = (bank: Edge, i: number) => {
            const { required, available } = fallbackTieIns[i];
            const stride = Math.max(1, cellSize);
            const attempts = Math.ceil(Math.min(48, Math.max(0, available - required)) / stride);
            for (let attempt = 0; attempt <= attempts; attempt++) {
                const station = Math.min(available, required + attempt * stride);
                const point = shoulderEnd(bank, i, station);
                if (!fenceObstruction([origin, point])) return { station, point };
            }
        };
        const fallbackAvailable = fallbackFits && !obstruction(origin, .5, nearby);
        const incoming = fallbackAvailable ? fallback(before, 0) : undefined;
        const outgoing = fallbackAvailable ? fallback(edge, 1) : undefined;
        const fallbackFence = incoming && outgoing ? [incoming.point, origin, outgoing.point] : [];
        if (fit.status === "as-is" || fenceHit || needsDifferentSections) {
            const blockedFence = fallbackFits && !fallbackFence.length ? "No clear fence connection through the landfill corner" : undefined;
            if (incoming && outgoing) {
                fallbackTieIns[0].required = incoming.station;
                fallbackTieIns[1].required = outgoing.station;
            }
            return [{ node: index, edges: [before.index, edge.index], ...fit, status: "as-is", shape: undefined,
                runs: [0, 0], material, rimHeights, tieIns: fallbackTieIns, needsDifferentSections: !fallbackFence.length,
                fence: fallbackFence, fallbackFence, surface: [],
                obstacles: [...new Set([...fit.obstacles, ...[fenceHit, blockedFence].filter((name): name is string => !!name)])] }];
        }
        return [{ node: index, edges: [before.index, edge.index], ...fit, material, rimHeights,
            tieIns, needsDifferentSections, fence, fallbackFence, surface }];
    });
}

export function calculatePreviewMinimums(outline: readonly MapPoint[], edges: readonly Edge[],
    choices: Readonly<Partial<Record<number, EdgeChoice>>>, profiles?: GradingProfiles,
    features?: readonly PlatFeature[], bounds?: SurveyBounds, focusEdge?: number) {
    const distances = measureGradingDistances(edges, choices, profiles, focusEdge);
    const surveyRun = profiles?.terrain?.[3]?.surveyRun ?? 48;
    const { corners } = distances;
    const selected = focusEdge === undefined ? edges : edges.filter(edge => edge.index === focusEdge);
    const checks: Record<number, GradingDistanceCheck[]> = {};
    const notices: Record<number, string[]> = {};
    const obstacles: Record<number, PlatFeature[]> = {};
    for (const edge of selected) {
        const choice = choices[edge.index];
        const edgeChecks: GradingDistanceCheck[] = checks[edge.index] = [];
        const edgeNotices: string[] = notices[edge.index] = [];
        obstacles[edge.index] = [];
        if (!choice || choice.treatment === "keep") {
            edgeNotices.push("Current grade stays. No new slope run or waste destination.");
            continue;
        }
        if (choice.treatment === "wall") {
            edgeNotices.push("Retaining walls are unavailable in this preview.");
            continue;
        }
        const slope = distances.slopes.find(item => item.edge.index === edge.index);
        const part = sectionEdge(edge, choice.section);
        if (!slope || !part) {
            edgeNotices.push("Choose a valid slope and survey the terrain to estimate the minimum.");
            continue;
        }
        if (features) obstacles[edge.index] = platBlockers(edge, choice, [], features, profiles);
        if(edge.curve?.first===edge.index && choice.treatment==="inward" && choice.ratio && !choice.section){
            // The terrain writer blends only at the two ends of the chain.
            // Internal station nodes consume no extra corner length.
            const arc=edge.curve;
            const members=edges.filter(e=>e.curve?.first===arc.first);
            const blend=Math.min(12,arc.length*.25);
            edgeChecks.push({label:"Length along the continuous bend",available:arc.length,
                required:Math.max(16,2*blend+minimumBodyLength),limit:"Only the two ends need blending room."});
            let tight:GradingDistanceCheck|undefined;
            for(const member of members){
                const rows=profiles?.filter(row=>row[0]===member.index)??[];
                for(const row of rows){
                    const station=Math.max(.01,Math.min(member.length-.01,row[1]));
                    const origin:MapPoint=[member.start[0]+station*member.along[0],member.start[1]+station*member.along[1]];
                    const required=Math.max(0,row[2]-row[4])*choice.ratio;
                    const available=Math.min(surveyRun,rayDistance(origin,member.inward,outline));
                    if(!tight||available-required<tight.available!-tight.required)
                        tight={label:"Inward run along bend",required,available,station,
                            limit:"Survey or opposite boundary at Edge "+(member.index+1)+"."};
                }
            }
            if(tight)edgeChecks.push(tight);
            edgeNotices.push("One slope across Edges "+(arc.first+1)+"–"+(arc.last+1)+".");
            continue;
        }
        const from = dot(subtract(part.start, edge.start), edge.along);
        const to = dot(subtract(part.end, edge.start), edge.along);
        const first = Math.max(from, slope.start ?? 0), last = Math.min(to, edge.length - (slope.end ?? 0));
        edgeChecks.push({ label: "Length along selected edge or subsection", available: to - from,
            required: first - from + to - last + minimumBodyLength,
            limit: `Corner joins leave ${Math.max(0, last - first).toFixed(1)} m for the slope body.` });
        edgeNotices.push(...corners.issues.filter(issue => issue.edges.includes(edge.index)).map(issue => issue.reason));
        const spans = distances.inside.filter(span => span.edge === edge.index);
        if (slope.run.innerRun > 0) {
            if (slope.run.innerRun > surveyRun)
                edgeChecks.push({ label: "Surveyed inward run", required: slope.run.innerRun,
                    available: surveyRun, limit: `${surveyRun} m terrain survey limit.` });
            const tightest = spans.reduce<typeof spans[number] | undefined>((best, span) =>
                !best || span.available - span.required < best.available - best.required ? span : best, undefined);
            edgeChecks.push(tightest ? { label: "Inward run", required: tightest.required,
                available: tightest.available, station: tightest.station,
                limit: `Edge ${tightest.other + 1}${tightest.required > slope.run.innerRun + precision ? " and its inward slope" : ""}.` }
                : { label: "Inward run", required: slope.run.innerRun, limit: "No usable inside span was measured." });
        }
        if (last > first && slope.run.outerRun > 0)
            edgeChecks.push(outsideClearance(edge, first, last, slope.run.outerRun, outline, surveyRun, features, bounds));
        for (const { edge: neighbor, reach } of slope.neighborFaces)
            edgeChecks.push({ label: `Join along as-is Edge ${neighbor.index + 1}`, required: reach,
                available: neighbor.length, limit: `Length of Edge ${neighbor.index + 1}.` });
        for (const face of distances.sharedFaces.filter(face => face.previous === edge || face.next === edge))
            edgeChecks.push({ label: `Both joins along as-is Edge ${face.edge.index + 1}`, required: face.required,
                available: face.edge.length, limit: `The two joins share Edge ${face.edge.index + 1}.` });
    }
    const balances = focusEdge === undefined
        ? distances.slopes.map(({ edge }) => estimateEdgeBalance(edge, choices[edge.index]!, profiles)) : [];
    const cut = balances.reduce((sum, balance) => sum + (balance?.cut ?? 0), 0);
    const fill = balances.reduce((sum, balance) => sum + (balance?.fill ?? 0), 0);
    const waste = balances.length && balances.every(balance => balance?.measured)
        ? { cut, shoulderFill: fill, surplus: Math.max(0, cut - fill), shortfall: Math.max(0, fill - cut) } : undefined;
    const exteriorTransitions = focusEdge === undefined
        ? reviewExteriorTransitions(edges, choices, corners, profiles, features, bounds) : [];
    return { distances, corners, checks, notices, obstacles, waste, exteriorTransitions };
}


// Count only opposing slope runs that actually meet at a surveyed station.
// Adjacent corner blends and shared mound space are handled separately.
export function opposingSlopeConflicts(distances: ReturnType<typeof measureGradingDistances>) {
    const runs = new Map(distances.slopes.map(s => [s.edge.index, s.run.innerRun]));
    const pairs = new Map<string, typeof distances.inside[number]>();
    for (const span of distances.inside) {
        const own = runs.get(span.edge) ?? 0;
        if (own <= 0 || (runs.get(span.other) ?? 0) <= 0 || span.required <= own + precision ||
            !distanceCheckFails({ ...span, label: "Inward run", limit: "" })) continue;
        const key = [Math.min(span.edge, span.other), Math.max(span.edge, span.other)].join("-");
        const old = pairs.get(key);
        if (!old || span.required - span.available > old.required - old.available) pairs.set(key, span);
    }
    return Array.from(pairs.values());
}
