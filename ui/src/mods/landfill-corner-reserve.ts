import { edgeGradeRuns, measuredHybrid, sectionCount } from "./landfill-grading-draft-model";
import type { Edge, EdgeChoice, GradeProfile, GradingProfiles, Treatment } from "./landfill-grading-draft-model";

type Point = readonly [number, number];

// A shoulder may stop one survey interval shy of the node. Its inside
// transition still meets the neighbouring grade. Never extend the footprint.
export function insideCornerCut(type: Treatment, adjacent: Treatment, gap: number,
    adjacentGap: number, distance: number, span: number, run: number, cosine: number, taper: number) {
    if ((type !== "hybrid" && type !== "inward") ||
        !["hybrid", "outward", "inward"].includes(adjacent) ||
        gap < 0 || adjacentGap < 0 || gap > 8 || adjacentGap > 8 ||
        !(distance > 0 && span > 0 && run > 0)) return;
    const width = Math.min(span * .45, 16, Math.max(4, run * (.5 - .25 * cosine)));
    if (distance >= width) return;
    // Ease toward the measured plane without cutting below it. Both ends
    // of the blend have zero extra displacement and zero extra derivative.
    const t = distance / width;
    const weight = 16 * t * t * (1 - t) * (1 - t);
    return taper + .24 * weight * taper * (1 - taper);
}

// One graded face ends on a fixed face. Blend the signed elevation change,
// never the absolute height. The existing node remains the end of the ramp.
export function fixedFaceJoin(neighbor: Treatment, span: number, run: number, cosine: number) {
    if ((neighbor !== "keep" && neighbor !== "wall") || !(span > 0 && run > 0)) return undefined;
    const width = Math.min(span * .45, Math.max(4, run * (.5 - .25 * Math.max(-1, Math.min(1, cosine)))));
    return { width, weight(distance: number, outsideDepth = 0) {
        // Round the exposed end back toward the fixed face. The crest stays
        // continuous, while the outer toe has a longer sideways transition.
        const depth = Math.max(0, Math.min(1, outsideDepth / run));
        const spanAtDepth = Math.min(span * .48, width * (1 + depth * .5));
        const t = Math.max(0, Math.min(1, distance / spanAtDepth));
        return t * t * (3 - 2 * t);
    }};
}

export function cornerTreatment(edge: Edge, choice: EdgeChoice | undefined, atEnd: boolean): Treatment {
    if (!choice || choice.section && (atEnd ? choice.section[1] < sectionCount(edge) : choice.section[0] > 0))
        return "keep";
    return choice.treatment;
}

export function describeCornerPair(first: Treatment, second: Treatment) {
    const kind = first === "wall" || second === "wall" ? "future-wall" :
        first === "inward" || second === "inward" || first === "hybrid" || second === "hybrid" ? "earthwork" :
        first === "outward" || second === "outward" ? "outward-transition" : "as-is";
    const wallTie = kind !== "future-wall" ? undefined
        : first === "wall" && second === "wall" ? "Join both wall crests. Review any change in height at the corner."
        : first === "outward" || second === "outward" ? "Tie the wall crest into the outward shoulder within the available ground."
        : first === "keep" || second === "keep" ? "Taper the wall height to meet the existing ground."
        : "Review the graded face and its waste movement beside the wall.";
    const exteriorPair = first === "hybrid" && second === "hybrid" ? "hybrid-hybrid" :
        first === "outward" && second === "outward" ? "outward-outward" :
        first === "outward" && second === "hybrid" || first === "hybrid" && second === "outward" ? "outward-hybrid" : undefined;
    const exteriorMaterial = exteriorPair === "hybrid-hybrid" ? "waste" : exteriorPair ? "dirt" : undefined;
    return { first, second, kind, wallTie, exteriorMaterial, exteriorPair } as const;
}

// Keep the cut inside the site, with a subcell tie at the adjacent face.
const cornerAccountingWidth = 10.5;
const boundaryBlend = .75;

export function inwardToUnchangedCorner(along: Point, inward: Point, neighborInward: Point, run: number) {
    const advance = dot(along, neighborInward);
    const insetAdvance = dot(inward, neighborInward);
    if (!Number.isFinite(run) || run <= 0 || Math.abs(advance) < .05) return undefined;
    const convex = advance > 0;
    const reserve = convex ? (cornerAccountingWidth + Math.max(0, -insetAdvance * run)) / advance : cornerAccountingWidth;
    const distanceToBoundary = (station: number, inset: number) =>
        convex ? Math.min(station, advance * station + insetAdvance * inset) : station;
    const factor = (station: number, inset: number) => Math.max(0, Math.min(1, distanceToBoundary(station, inset) / boundaryBlend));
    return { reserve: Math.max(cornerAccountingWidth, reserve), distanceToBoundary, factor };
}

export function alongUnchangedNeighbor(direction: Point, inward: Point, run: number) {
    const climb = dot(direction, inward);
    return climb > .05 ? run / climb : 0;
}

export type CornerEdge = {
    farNode: Point;
    inward: Point;
    inwardRun: number;
    outwardRun: number;
    join?: { boundaryHeight: number; horizontalPerMetre: number };
};

const tolerance = .00001;
const dot = (a: Point, b: Point) => a[0] * b[0] + a[1] * b[1];
const subtract = (a: Point, b: Point): Point => [a[0] - b[0], a[1] - b[1]];
const cross = (a: Point, b: Point) => a[0] * b[1] - a[1] * b[0];

function clip(points: Point[], distance: (point: Point) => number) {
    const result: Point[] = [];
    for (let i = 0; i < points.length; i++) {
        const a = points[i], b = points[(i + 1) % points.length];
        const da = distance(a), db = distance(b);
        if (da >= -tolerance) result.push(a);
        if ((da < -tolerance) !== (db < -tolerance)) {
            const fraction = da / (da - db);
            result.push([a[0] + fraction * (b[0] - a[0]), a[1] + fraction * (b[1] - a[1])]);
        }
    }
    return result;
}

/**
 * Intersects the two planned grading strips in plan view. Each run is measured
 * horizontally from the landfill boundary (surveyed rise × the selected H:V).
 * Edges are supplied in polygon order: incoming first, outgoing second.
 */
export function calculateCornerReserve(node: Point, incoming: CornerEdge, outgoing: CornerEdge, transition: number) {
    const edges = [incoming, outgoing];
    const raw = edges.map(edge => subtract(edge.farNode, node));
    const lengths = raw.map(vector => Math.hypot(...vector));
    if (!Number.isFinite(transition) || transition < 0 ||
        lengths.some(length => !Number.isFinite(length) || length < tolerance) ||
        edges.some(({ inward, inwardRun, outwardRun }) =>
            !Number.isFinite(inwardRun) || !Number.isFinite(outwardRun) || inwardRun < 0 || outwardRun < 0 ||
            !inward.every(Number.isFinite) || Math.abs(Math.hypot(...inward) - 1) > .001) ||
        edges.some(({ join }) => join && (!Number.isFinite(join.boundaryHeight) ||
            !Number.isFinite(join.horizontalPerMetre) || join.horizontalPerMetre <= 0))) return undefined;
    const along = raw.map(([x, z], i): Point => [x / lengths[i], z / lengths[i]]);
    if (edges.some((edge, i) => Math.abs(dot(edge.inward, along[i])) > .001)) return undefined;
    const angle = Math.acos(Math.max(-1, Math.min(1, dot(along[0], along[1])))) * 180 / Math.PI;
    if (angle < tolerance) return undefined;
    const concave = cross(along[0], along[1]) * cross(along[1], outgoing.inward) > tolerance;
    const edgesWithWork = edges.filter(edge => edge.inwardRun + edge.outwardRun > tolerance).length;
    const world = (station: number, inset: number): Point => [
        station * along[0][0] + inset * incoming.inward[0],
        station * along[0][1] + inset * incoming.inward[1],
    ];
    let overlap: Point[] = [];
    if (edgesWithWork === 2) {
        overlap = [world(0, -incoming.outwardRun), world(lengths[0], -incoming.outwardRun),
            world(lengths[0], incoming.inwardRun), world(0, incoming.inwardRun)];
        overlap = clip(overlap, point => dot(point, along[1]));
        overlap = clip(overlap, point => lengths[1] - dot(point, along[1]));
        overlap = clip(overlap, point => dot(point, outgoing.inward) + outgoing.outwardRun);
        overlap = clip(overlap, point => outgoing.inwardRun - dot(point, outgoing.inward));
    }
    const overlapLength = along.map(vector => Math.max(0, ...overlap.map(point => dot(point, vector))));
    const heightDifference = incoming.join && outgoing.join ?
        Math.abs(incoming.join.boundaryHeight - outgoing.join.boundaryHeight) : 0;
    // The proposed corner meets the two finished rim heights halfway. This also
    // reserves a join when different rim heights have little plan-view overlap.
    const heightTransition = edges.map(({ join }) => heightDifference / 2 * (join?.horizontalPerMetre ?? 0));
    const required = overlapLength.map((distance, i) =>
        edgesWithWork > 0 ? Math.max(distance, heightTransition[i]) + transition : 0);
    return {
        angle: concave ? 360 - angle : angle,
        overlapLength,
        heightTransition,
        required,
        faceReach: [0, 0],
        reserve: required.map((distance, i) => Math.min(distance, lengths[i])),
        consumesEdge: required.map((distance, i) => distance >= lengths[i] - tolerance),
        polygon: overlap.map(([x, z]): Point => [node[0] + x, node[1] + z]),
    };
}

/** Metre stations along an outward or hybrid edge, after obstacle screening. */
export function trimGradingSectionsToCornerReserves(
    sections: readonly (readonly [number, number])[], length: number, startReserve: number, endReserve: number,
): [number, number][] {
    const endLimit = length - endReserve;
    if (![length, startReserve, endReserve].every(Number.isFinite) ||
        startReserve < 0 || endReserve < 0 || endLimit - startReserve <= tolerance) return [];
    return sections.flatMap(([start, end]) => {
        const clipped: [number, number] = [Math.max(start, startReserve), Math.min(end, endLimit)];
        return clipped[1] - clipped[0] > tolerance ? [clipped] : [];
    });
}

type CornerReservation = NonNullable<ReturnType<typeof calculateCornerReserve>>;
type CornerIssue = { node: number; edges: number[]; reason: string };

function cornerProfile(edge: Edge, choice: EdgeChoice | undefined, atEnd: boolean,
    profiles: GradingProfiles): CornerEdge | undefined {
    const farNode = atEnd ? edge.start : edge.end;
    const base = { farNode, inward: edge.inward, inwardRun: 0, outwardRun: 0 };
    if (!choice || cornerTreatment(edge, choice, atEnd) === "keep") return base;
    const distance = atEnd ? edge.length : 0;
    const sample = profiles.reduce<GradeProfile | undefined>((nearest, row) =>
        row[0] === edge.index && row.slice(1).every(Number.isFinite) &&
        (!nearest || Math.abs(row[1] - distance) < Math.abs(nearest[1] - distance)) ? row : nearest, undefined);
    if (!sample || !choice.ratio || choice.treatment === "wall") return undefined;
    if (choice.treatment === "hybrid" && profiles.terrain) {
        const hybrid = measuredHybrid(edge, choice, profiles);
        const measured = hybrid?.at(atEnd ? Math.max(0, edge.length - .01) : 0);
        if (!hybrid?.complete || !measured) return undefined;
        return { ...base, inwardRun: measured.crest + measured.reach, outwardRun: measured.reach - measured.crest,
            join: { boundaryHeight: sample[4] + measured.elevation - measured.crest / choice.ratio, horizontalPerMetre: choice.ratio } };
    }
    const rise = Math.max(1, sample[2] - sample[4]);
    const outsideRise = choice.treatment === "outward" ? rise : choice.treatment === "hybrid" ? rise / 2 : 0;
    return { ...base, inwardRun: (rise - outsideRise) * choice.ratio, outwardRun: outsideRise * choice.ratio,
        join: { boundaryHeight: sample[4] + outsideRise, horizontalPerMetre: choice.ratio } };
}

// The exterior setback belongs only to the intersecting shoulder strips.
// Crest height differences and interior cuts blend within the finished faces.
// Reconstruct full profiles so a previously trimmed end cannot lock itself out.
export function shoulderBounds(edges: readonly Edge[], choices: Readonly<Partial<Record<number, EdgeChoice>>>,
    edge: Edge, grade: EdgeChoice, profiles: GradingProfiles) {
    const count = sectionCount(edge), spacing = edge.length / count;
    const exterior = (e: Edge, g: EdgeChoice | undefined, end: boolean) => {
        if (!g || !g.ratio || (g.treatment !== "outward" && g.treatment !== "hybrid")) return;
        const full = { ...g, section: undefined };
        const profile = cornerProfile(e, full, end, profiles);
        const run = profile?.outwardRun ?? edgeGradeRuns(e, g, profiles, "maximum")?.outerRun;
        if (run === undefined || !Number.isFinite(run) || run <= 0) return;
        return { farNode: end ? e.start : e.end, inward: e.inward, inwardRun: 0, outwardRun: run };
    };
    const reserve = (end: boolean) => {
        const other = edges[(edge.index + (end ? 1 : edges.length - 1)) % edges.length];
        const neighbor = exterior(other, choices[other.index], !end);
        if (!neighbor) return 0;
        const own = exterior(edge, grade, end);
        if (!own) return 0;
        const fit = end ? calculateCornerReserve(edge.end, own, neighbor, 0)
            : calculateCornerReserve(edge.start, neighbor, own, 0);
        return fit?.overlapLength[end ? 0 : 1] ?? 0;
    };
    const start = reserve(false), end = reserve(true);
    const stations = (m: number) => Math.max(0, Math.ceil((m - tolerance) / spacing));
    return { low: stations(start), high: count - stations(end), start, end };
}

/** Check all reservations first. A final plan then needs a verified transition at every affected node. */
export function reviewCornerReservations(edges: readonly Edge[], choices: Readonly<Partial<Record<number, EdgeChoice>>>,
    profiles: GradingProfiles, margin: number,
    verifiedTransitions?: Readonly<Partial<Record<number, { fits: boolean; reason?: string }>>>) {
    const reservations: Record<number, CornerReservation> = {};
    const starts: Record<number, number> = {};
    const ends: Record<number, number> = {};
    const remaining: Record<number, number> = {};
    const issues: CornerIssue[] = [];
    const pendingNodes: number[] = [];
    const localInwardJoins = new Set<number>();
    const purposes: Record<number, "earthwork" | "transition"> = {};
    const pairs: Record<number, ReturnType<typeof describeCornerPair>> = {};
    const selected = new Set(edges.filter(edge => choices[edge.index] && choices[edge.index]?.treatment !== "keep")
        .map(edge => edge.index));
    for (let i = 0; i < edges.length; i++) {
        const next = edges[i];
        const previous = edges[(i + edges.length - 1) % edges.length];
        const node = next.index;
        const pair = describeCornerPair(cornerTreatment(previous, choices[previous.index], true),
            cornerTreatment(next, choices[next.index], false));
        pairs[node] = pair;
        const incoming = cornerProfile(previous, choices[previous.index], true, profiles);
        const outgoing = cornerProfile(next, choices[next.index], false, profiles);
        const affected = [previous.index, next.index].filter((index, side) => {
            const profile = side === 0 ? incoming : outgoing;
            return selected.has(index) && (!profile || profile.join);
        });
        if (!affected.length) continue;
        purposes[node] = pair.kind === "earthwork" ? "earthwork" : "transition";
        let reserve = incoming && outgoing && Math.hypot(...subtract(previous.end, next.start)) < .1
            ? calculateCornerReserve(next.start, incoming, outgoing, margin) : undefined;
        if (reserve && incoming && outgoing && affected.length === 1 && choices[affected[0]]?.treatment === "inward") {
            const isIncoming = affected[0] === previous.index;
            const direction: Point = isIncoming ? [-previous.along[0], -previous.along[1]] : next.along;
            const neighborDirection: Point = isIncoming ? next.along : [-previous.along[0], -previous.along[1]];
            const active = isIncoming ? incoming : outgoing;
            const unchanged = isIncoming ? outgoing : incoming;
            if (dot(direction, neighborDirection) <= -.9 && dot(active.inward, unchanged.inward) >= .9) {
                // A nearly straight neighboring edge extends behind the active strip.
                // Taper the cut along its own edge and hold the other face in place.
                const length = isIncoming ? previous.length : next.length;
                const distance = Math.min(length, cornerAccountingWidth);
                const consumes = cornerAccountingWidth >= length - tolerance;
                reserve = { ...reserve, required: isIncoming ? [cornerAccountingWidth, 0] : [0, cornerAccountingWidth],
                    faceReach: [0, 0], reserve: isIncoming ? [distance, 0] : [0, distance],
                    consumesEdge: isIncoming ? [consumes, false] : [false, consumes] };
                localInwardJoins.add(node);
            } else {
                const blend = inwardToUnchangedCorner(direction, active.inward, unchanged.inward, active.inwardRun);
                if (!blend) reserve = undefined;
                else {
                    const length = isIncoming ? previous.length : next.length;
                    const distance = Math.min(length, blend.reserve);
                    const consumes = blend.reserve >= length - tolerance;
                    const faceReach = alongUnchangedNeighbor(neighborDirection, active.inward, active.inwardRun);
                    reserve = { ...reserve, required: isIncoming ? [blend.reserve, 0] : [0, blend.reserve],
                        faceReach: isIncoming ? [0, faceReach] : [faceReach, 0],
                        reserve: isIncoming ? [distance, 0] : [0, distance],
                        consumesEdge: isIncoming ? [consumes, false] : [false, consumes] };
                }
            }
        }
        if (!reserve) {
            issues.push({ node, edges: affected, reason: pair.kind === "future-wall"
                ? `This corner meets a retaining wall. ${pair.wallTie} Wall transitions are planned for a later version.`
                : "The corner needs valid survey profiles for the selected slopes." });
            continue;
        }
        reservations[node] = reserve;
        ends[previous.index] = reserve.reserve[0];
        starts[next.index] = reserve.reserve[1];
        const result = verifiedTransitions?.[node];
        if (!result) pendingNodes.push(node);
        else if (!result.fits) issues.push({ node, edges: affected,
            reason: result.reason ?? "The corner transition does not fit." });
    }
    for (let i = 0; i < edges.length; i++) {
        const edge = edges[i];
        if (!selected.has(edge.index)) continue;
        const start = starts[edge.index] ?? 0;
        const end = ends[edge.index] ?? 0;
        remaining[edge.index] = Math.max(0, edge.length - start - end);
        if (remaining[edge.index] <= tolerance) {
            const previous = edges[(i + edges.length - 1) % edges.length];
            const next = edges[(i + 1) % edges.length];
            const connected = [edge.index, previous.index, next.index].filter(index => selected.has(index));
            issues.push({ node: edge.index, edges: [...new Set(connected)],
                reason: `Corner reservations leave no gradeable length on Edge ${edge.index + 1}.` });
        }
    }
    const status = issues.length ? "blocked" : pendingNodes.length ? "provisional" : "verified";
    return { status, reservations, starts, ends, remaining, issues, pendingNodes, purposes, pairs, localInwardJoins };
}

// Follow the survey ray back from the opposite boundary. At an angle it
// can leave a shortened section through the side before reaching its crest.
export function opposingReach(along:number, drift:number, first:number, last:number, depth:number) {
    if (first >= last || depth <= 0) return 0;
    if (Math.abs(drift)<1e-8) return along>=first && along<=last ? depth : 0;
    const a=(first-along)/drift, b=(last-along)/drift;
    const exit=Math.min(depth, Math.max(a,b));
    return exit>Math.max(0,Math.min(a,b)) ? exit : 0;
}

export function measureGradingDistances(edges: readonly Edge[], choices: Readonly<Partial<Record<number, EdgeChoice>>>,
    profiles: readonly GradeProfile[] = [], focusEdge?: number) {
    const corners = reviewCornerReservations(edges, choices, profiles, 3);
    const sharedFaces = edges.flatMap((edge, index) => {
        const previous = edges[(index + edges.length - 1) % edges.length];
        const next = edges[(index + 1) % edges.length];
        const first = corners.reservations[edge.index]?.faceReach[1] ?? 0;
        const last = corners.reservations[next.index]?.faceReach[0] ?? 0;
        return first > 0 && last > 0 ? [{ edge, previous, next, required: first + last }] : [];
    });
    const slopes = edges.flatMap((edge, index) => {
        const choice = choices[edge.index];
        if (!choice) return [];
        const run = edgeGradeRuns(edge, choice, profiles, "maximum");
        if (!run) return [];
        const previous = edges[(index + edges.length - 1) % edges.length];
        const next = edges[(index + 1) % edges.length];
        const firstCorner = corners.reservations[edge.index];
        const lastCorner = corners.reservations[next.index];
        const neighborFaces = [
            { edge: previous, reach: firstCorner?.faceReach[0] ?? 0 },
            { edge: next, reach: lastCorner?.faceReach[1] ?? 0 },
        ].filter(face => face.reach > 0);
        const start = firstCorner?.required[1] ?? (choice.section && choice.section[0] > 0 ? 0 : undefined);
        const end = lastCorner?.required[0] ?? (choice.section && choice.section[1] < sectionCount(edge) ? 0 : undefined);
        return [{ edge, run, start, end, neighborFaces }];
    });
    const byEdge = new Map(slopes.map(slope => [slope.edge.index, slope]));
    const inside = slopes.flatMap(({ edge, run, start, end }) => {
        if (run.innerRun === 0 || (focusEdge !== undefined && edge.index !== focusEdge)) return [];
        const first = Math.max(start ?? 0, dot(subtract(run.part.start, edge.start), edge.along));
        const last = Math.min(edge.length - (end ?? 0), dot(subtract(run.part.end, edge.start), edge.along));
        if (last <= first) return [];
        const count = Math.ceil((last - first) / 8);
        const tightest = new Map<number, { other: number; required: number; available: number; station: number }>();
        for (let i = 0; i < count; i++) {
            const station = first + (last - first) * (i + .5) / count;
            const point: Point = [edge.start[0] + station * edge.along[0], edge.start[1] + station * edge.along[1]];
            let hit: { edge: Edge; available: number; along: number } | undefined;
            for (const boundary of edges) {
                if (boundary === edge) continue;
                const denominator = cross(edge.inward, boundary.along);
                if (Math.abs(denominator) < tolerance) continue;
                const offset = subtract(boundary.start, point);
                const available = cross(offset, boundary.along) / denominator;
                const along = cross(offset, edge.inward) / denominator;
                if (available > tolerance && along >= 0 && along <= boundary.length &&
                    (!hit || available < hit.available)) hit = { edge: boundary, available, along };
            }
            if (!hit) continue;
            const other = byEdge.get(hit.edge.index);
            const alignment = -dot(edge.inward, hit.edge.inward);
            const reach = other && alignment >= .5 ? opposingReach(hit.along,
                -dot(edge.inward,hit.edge.along),
                Math.max(other.start ?? 0, dot(subtract(other.run.part.start, hit.edge.start), hit.edge.along)),
                Math.min(hit.edge.length - (other.end ?? 0), dot(subtract(other.run.part.end, hit.edge.start), hit.edge.along)),
                other.run.innerRun / alignment) : 0;
            const required = run.innerRun + reach;
            const previous = tightest.get(hit.edge.index);
            if (!previous || hit.available - required < previous.available - previous.required)
                tightest.set(hit.edge.index, { other: hit.edge.index, required, available: hit.available, station });
        }
        return [...tightest.values()].map(span => ({ edge: edge.index, ...span }));
    });
    return { slopes, inside, sharedFaces, corners };
}
