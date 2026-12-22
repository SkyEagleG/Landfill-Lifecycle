import type { MapPoint } from "./landfill-grading-draft-model";

type Banks = readonly [number, number];
export type ExteriorCornerShape = {
    limit: number;
    ray(fraction: number): { direction: MapPoint; run: number };
    shorten(factor: number): ExteriorCornerShape | undefined;
    sample(point: MapPoint): { height: number; taper: number } | undefined;
};
export type ExteriorTransitionPlan = {
    fallbackFence?: readonly MapPoint[];
    node: number;
    status: "full" | "shortened" | "as-is";
    material: "dirt" | "waste";
    rimHeights: Banks;
    runs: Banks;
    tieIns: readonly { required: number; available: number }[];
    needsDifferentSections: boolean;
    shape?: ExteriorCornerShape;
    surface: readonly MapPoint[];
    fence: readonly MapPoint[];
};

export type CornerFinish = Pick<ExteriorTransitionPlan, "node" | "material" | "surface" | "fence" | "status"> & { edgeShoulder?: boolean };

// A mixed plan stores the curved join in the two shoulder polygons, with one shared off-boundary endpoint.
export function shoulderJoins(finish: readonly CornerFinish[], outline: readonly (readonly number[])[]) {
    const result = new Map<number, { point: MapPoint; material: string }>();
    for (const a of finish) {
        if (!a.edgeShoulder || !a.surface.length || !a.fence.length || !outline.length) continue;
        const node = (a.node + 1) % outline.length;
        const point = a.fence[a.fence.length - 1];
        if (Math.hypot(point[0] - outline[node][0], point[1] - outline[node][1]) < 1) continue;
        const b = finish.find(s => s.edgeShoulder && s.node === node && s.surface.length && s.fence.length &&
            Math.hypot(point[0] - s.fence[0][0], point[1] - s.fence[0][1]) < .001);
        if (b && !finish.some(s => !s.edgeShoulder && s.node === node))
            result.set(node, { point, material: a.material === "dirt" || b.material === "dirt" ? "soil" : "waste" });
    }
    return result;
}

export function encodeCornerFinish(corners: readonly CornerFinish[]) {
    const path = (points: readonly MapPoint[]) =>
        points.flatMap(point => point.map(coordinate => coordinate.toFixed(4))).join(",");
    const geometry = corners.filter(corner => corner.status === "as-is" ? corner.surface.length === 0 && corner.fence.length === 3 :
        corner.surface.length >= 3 && corner.fence.length >= 2);
    return geometry.length ? "^" + geometry.map(corner => [corner.node, corner.status === "as-is" ? 3 : corner.status === "shortened" ? 2 : 1,
        path(corner.surface), path(corner.fence)].join("/")).join(";") : "";
}
const cross = (a: MapPoint, b: MapPoint) => a[0] * b[1] - a[1] * b[0];
const dot = (a: MapPoint, b: MapPoint) => a[0] * b[0] + a[1] * b[1];
const clamp = (value: number) => Math.min(1, Math.max(0, value));

/** The two ends of the fan match the adjoining banks' heights, runs and slopes. */
export function exteriorCornerShape(node: MapPoint, elevation: Banks | number, first: MapPoint, last: MapPoint,
    runs: Banks, ratios: Banks, interiorAngle: number, surveyRun = 48): ExteriorCornerShape | undefined {
    const heights: Banks = typeof elevation === "number" ? [elevation, elevation] : elevation;
    const sweep = (180 - interiorAngle) * Math.PI / 180;
    const winding = Math.sign(cross(first, last));
    if (!heights.every(Number.isFinite) || sweep < .001 || sweep >= Math.PI || !winding ||
        runs.some(run => !Number.isFinite(run) || run < 0 || run > surveyRun) ||
        ratios.some(ratio => !Number.isFinite(ratio) || ratio < 2 || ratio > 10) ||
        Math.abs(Math.acos(Math.max(-1, Math.min(1, dot(first, last)))) - sweep) > .001) return;
    const angle = Math.atan2(first[1], first[0]);
    const limit = Math.max(...runs);
    const toeStart: MapPoint = [first[0] * runs[0], first[1] * runs[0]];
    const toeEnd: MapPoint = [last[0] * runs[1], last[1] * runs[1]];
    const toeSpan: MapPoint = [toeEnd[0] - toeStart[0], toeEnd[1] - toeStart[1]];
    const ray = (fraction: number) => {
        const bearing = angle + winding * clamp(fraction) * sweep;
        const direction: MapPoint = [Math.cos(bearing), Math.sin(bearing)];
        if (fraction <= 0) return { direction, run: runs[0] };
        if (fraction >= 1) return { direction, run: runs[1] };
        const denominator = cross(direction, toeSpan);
        // A clear corner connects the two toes directly. A shortened corner keeps the same straight connection.
        return { direction, run: Math.abs(denominator) > .000001 ? Math.max(0, cross(toeStart, toeEnd) / denominator) : 0 };
    };
    return {
        limit, ray,
        shorten: (factor: number) => exteriorCornerShape(node, heights, first, last,
            [runs[0] * clamp(factor), runs[1] * clamp(factor)], ratios, interiorAngle, surveyRun),
        sample(point: MapPoint) {
            const offset: MapPoint = [point[0] - node[0], point[1] - node[1]];
            const distance = Math.hypot(...offset);
            if (distance < .001 || distance > limit ||
                winding * cross(first, offset) < -.00001 || winding * cross(offset, last) < -.00001) return;
            const fraction = clamp(Math.atan2(Math.abs(cross(first, offset)), dot(first, offset)) / sweep);
            const { run } = ray(fraction);
            if (distance >= run) return;
            const grade = (1 - fraction) / ratios[0] + fraction / ratios[1];
            const height = heights[0] + fraction * (heights[1] - heights[0]);
            return { height: height - distance * grade, taper: clamp((run - distance) / 4) };
        },
    };
}

/** Preserve the grade on each bank and shorten the whole join together to avoid a pinched slope. */
export function fitExteriorCorner(shape: NonNullable<ReturnType<typeof exteriorCornerShape>>,
    clearance: (direction: MapPoint, requested: number) => { available: number; obstacle?: string },
    minimumRun: number) {
    const sampleCount = 16;
    const rays = Array.from({ length: sampleCount + 1 }, (_, index) => {
        const { direction, run } = shape.ray(index / sampleCount);
        const clear = run > .001 ? clearance(direction, run) : { available: 0 };
        return { requested: run, available: clear.available, obstacle: clear.obstacle };
    });
    const factor = Math.min(1, ...rays.filter(ray => ray.requested > .001)
        .map(ray => clamp(ray.available / ray.requested)));
    const proposed: Banks = [rays[0].requested, rays[sampleCount].requested];
    const shortened: Banks = [proposed[0] * factor, proposed[1] * factor];
    const tooNarrow = proposed.some((run, bank) => run > .001 && shortened[bank] < minimumRun);
    const status = factor >= .9999 ? "full" : tooNarrow || factor <= .001 ? "as-is" : "shortened";
    const runs: Banks = status === "as-is" ? [0, 0] : shortened;
    return { status, proposed, runs, rays, shape: status === "as-is" ? undefined : shape.shorten(factor),
        obstacles: [...new Set(rays.filter(ray => ray.available < ray.requested)
        .flatMap(ray => ray.obstacle ? [ray.obstacle] : []))] } as const;
}
