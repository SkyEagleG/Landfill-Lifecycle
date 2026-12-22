import { curveRuns } from "./landfill-curve-runs";
import { outwardCrest } from "./landfill-hybrid-profile";
import { inwardRanges } from "./landfill-inward-fit";
import { adaptiveOutward, adaptiveFit } from "./landfill-adaptive-outward";
import { LandfillHelp } from "./landfill-help";
import React, { DependencyList, useCallback, useEffect, useId, useLayoutEffect, useMemo, useRef, useState } from "react";
import { createPortal } from "react-dom";
import { bindValue, trigger, useValue } from "cs2/api";
import { ActionButton, Dropdown, PlatSurveyProgress, ProgressGauge } from "./landfill-ui-controls";
import { ConversionGallery } from "./landfill-conversion";
import type { ConversionPreviewAssessment, Workflow } from "./landfill-conversion";
import { FailureInfo, useTooltip } from "./landfill-tooltip";
import { decodeChoices, defaultChoice, draftScreen, edgeGradeRuns, encodeAdditionalSubsection, encodeChoices, encodeMoundLayout, estimateEdgeBalance, getBounds, getEdges, getZones, measuredHybrid,
    gradeLabel, inwardLayouts, mapPoint, ratios, readAdditionalSubsections, readMoundLayout, receiverRadius, sectionCount, sectionLabel, slopeOutsideSurvey, surveyedCrossSection } from "./landfill-grading-draft-model";
import type { Edge, EdgeChoice, EdgeSection, GradeTerrainGrid, GradingProfiles, InwardLayout, MapPoint, Mound, Receiver, SurveyPoint, Treatment, Zone } from "./landfill-grading-draft-model";
import { calculatePreviewMinimums, distanceCheckFails, opposingSlopeConflicts } from "./landfill-grading-minimums";
import { calculateGradingEarthwork, measuredHybridWork, reviewShoulderFence, sampleGradingEarthwork, sampleOutwardCrest } from "./landfill-grading-earthwork";
import { prepareTerrainStationIndex } from "./landfill-hybrid-profile";
import { encodeCornerFinish, shoulderJoins } from "./landfill-exterior-corner";
import { cornerTreatment, describeCornerPair, shoulderBounds } from "./landfill-corner-reserve";
import type { CornerFinish } from "./landfill-exterior-corner";
import type { GradingDistanceCheck } from "./landfill-grading-minimums";
import { findMoundLayouts, moundName, sampleDraftMounds, sampleMoundLayouts } from "./landfill-grading-mounds";
import type { MoundSpace } from "./landfill-grading-mounds";
import { moundHitsPlat, hybridBuildingConflict, platBlockers, platClearSections, platFeatureName, platLayers, platPaths, platSubsectionGaps, sampleRecommendedPlatGrade } from "./landfill-plat-survey";
import type { PlatFeature, SurveyBounds } from "./landfill-plat-survey";
import { ObstacleMap } from "./landfill-obstacle-map";
import styles from "./landfill-grading-draft.module.scss";

const distanceLabel = (metres: number) => `${metres.toFixed(1)} m`;
const isReceivingIssue = (reason?: string) => !!reason &&
    (reason === noReceivingSpace || reason.startsWith("No receiving layout fits ") || reason.startsWith("Too much waste to relocate "));
const isIntrinsicReceivingLimit = (reason?: string) => !!reason &&
    reason.startsWith("No receiving layout fits ") && reason.endsWith(" on this site.");
const receivingConflictStyle = { color: "#ffe084", borderColor: "#ad883c", opacity: 1 };

function describeSlopeRun(run: NonNullable<ReturnType<typeof edgeGradeRuns>>) {
    if (run.outward) return `${distanceLabel(run.outward.inset + run.outerRun)} from crest to toe, including ${distanceLabel(run.outerRun)} outside the boundary`;
    return [run.innerRun > 0 && `${distanceLabel(run.innerRun)} inside`,
        run.outerRun > 0 && `${distanceLabel(run.outerRun)} outside`].filter(Boolean).join(" and ");
}

function describeDistanceCheck(check: GradingDistanceCheck) {
    const station = check.station === undefined ? "" : ` at ${distanceLabel(check.station)} along the edge`;
    const available = check.available === undefined ? "available space unknown" : `${distanceLabel(check.available)} available`;
    const blocked = distanceCheckFails(check) ? ` Short by ${distanceLabel(check.required - check.available!)}.` : "";
    return `${check.label}${station} · ${distanceLabel(check.required)} minimum / ${available}.${blocked} ${check.limit}`;
}

function DestinationMinimums({ dimensions, layouts }: {
    dimensions?: ReadonlyMap<InwardLayout, MoundSpace>;
    layouts?: ReadonlyMap<InwardLayout, Mound[]>;
}) {
    if (!dimensions) return null;
    return <ul>{inwardLayouts.map(layout => {
        const space = dimensions.get(layout);
        if (!space) return null;
        return <li key={layout}>
            {`${moundName(layout)} - needs ${distanceLabel(space.clearWidth)} width per mound. Best surveyed width: ${distanceLabel(space.availableWidth)}. Added height: ${distanceLabel(space.requiredHeight)}.`}
            {space.requiredCount > 1 && (` ${space.foundCount} of ${space.requiredCount} positions found. ${distanceLabel(space.requiredSpacing)} minimum centre spacing${space.availableSpacing === undefined ? "." : ` / ${distanceLabel(space.availableSpacing)} measured.`}`)}
            {` ${layouts?.has(layout) ? "Placement found." : `Limit: ${space.limit}`}`}
        </li>;
    })}</ul>;
}

const treatments: { id: Treatment; label: string; detail: string }[] = [
    { id: "keep", label: "As is", detail: "Retain the existing grade. Steep ground can still limit access and cover maintenance." },
    { id: "wall", label: "Retaining wall", detail: "Retaining walls are planned for a later version." },
    { id: "outward", label: "Slope outward", detail: "Build a dirt shoulder outside the landfill. Check clearance, cover and the future perimeter." },
    { id: "inward", label: "Slope inward", detail: "Cut back the edge and move waste to a receiving area inside the landfill." },
    { id: "hybrid", label: "Hybrid slope", detail: "Fit equal horizontal reaches on either side of the surveyed crest. Use the inside cut for the shoulder and order topsoil for any remaining fill." },
];
const destinationNames: Record<Receiver, string> = {
    interior: "Interior cell", rim: "Inner-rim cell", near: "Near shoulder", outer: "Outer shoulder",
    "split-interior": "Shoulder + interior cell", "split-rim": "Shoulder + inner-rim cell",
};
const edgeClasses = { keep: "", inward: styles.inwardEdge, outward: styles.outwardEdge, wall: styles.wallEdge, hybrid: styles.hybridEdge };
const points = (polygon: readonly MapPoint[]) => polygon.map(([x, z]) => `${x},${-z}`).join(" ");
const polygonPath = (polygon: readonly MapPoint[]) => `M${points(polygon).replace(/ /g, " L")} Z`;

function routeArrow(source: MapPoint, target: MapPoint, size: number): string {
    const dx = target[0] - source[0], dz = target[1] - source[1];
    const distance = Math.hypot(dx, dz);
    if (distance < 0.1) return "";
    size = Math.min(size, distance * 0.46);
    const tip: MapPoint = [target[0] - dx / distance * size * 0.7, target[1] - dz / distance * size * 0.7];
    const baseX = tip[0] - dx / distance * size * 1.2, baseZ = tip[1] - dz / distance * size * 1.2;
    const halfX = -dz / distance * size * 0.62, halfZ = dx / distance * size * 0.62;
    return points([tip, [baseX + halfX, baseZ + halfZ], [baseX - halfX, baseZ - halfZ]]);
}

type DraftSurvey = { outline: SurveyPoint[]; cells: SurveyPoint[]; completedReceiver?: SurveyPoint; profiles?: GradingProfiles };
type DefaultGradePlan = Record<number, EdgeChoice>;

function measuredFenceCheck(edge: Edge, work: ReturnType<typeof calculateGradingEarthwork>,
    profiles: GradingProfiles | undefined, features: readonly PlatFeature[]) {
    const grid = profiles?.terrain?.[3];
    if (!grid || !work) return { issue: "Conduct a plat survey to measure the replacement fence." };
    const points = work.changes.filter(cell => cell.edge === edge.index && (cell.region === 1 || cell.region === 3))
        .map(({ x, z }): MapPoint => [grid.origin[0] + x * grid.step[0], grid.origin[1] + z * grid.step[1]]);
    return reviewShoulderFence(edge, points, features);
}

const nextPreviewFrame = () => new Promise<void>(resolve => window.setTimeout(resolve, 16));

const previewTimeoutMs = 15000;
const previewTimeoutMessage = "This check timed out.";
const previewFrameBudgetMs = 4;
const pendingPreviewSteps: (() => void)[] = [];
let previewFramePending = false;

function schedulePreviewFrame() {
    if (previewFramePending) return;
    previewFramePending = true;
    requestAnimationFrame(() => {
        const deadline = performance.now() + previewFrameBudgetMs;
        // Cohtml can return one timestamp for an entire frame. A clock-only
        // loop then exhausts the whole generator before input can run again.
        let remaining = 96;
        const wall = Date.now();
        try {
        do {
            const step = pendingPreviewSteps.shift();
            if (!step) break;
            step();
        } while (--remaining > 0 && performance.now() < deadline && Date.now()-wall < previewFrameBudgetMs);
        } finally {
            previewFramePending = false;
            if (pendingPreviewSteps.length) schedulePreviewFrame();
        }
    });
}

function runPreviewCalculation<T>(work: Generator<void, T>, active: () => boolean, timeoutMs = previewTimeoutMs): Promise<T | undefined> {
    const expires = Date.now() + timeoutMs;
    return new Promise((resolve, reject) => {
        const step = () => {
            try {
                if (!active()) {
                    work.return?.(undefined as T);
                    resolve(undefined);
                    return;
                }
                if (Date.now() >= expires) {
                    work.return?.(undefined as T);
                    reject(new Error(previewTimeoutMessage));
                    return;
                }
                const result = work.next();
                if (result.done) resolve(result.value);
                else pendingPreviewSteps.push(step);
            } catch (error) {
                reject(error);
            }
        };
        pendingPreviewSteps.push(step);
        schedulePreviewFrame();
    });
}

function usePreviewJob<T>(calculate: () => Generator<void, T>, dependencies: DependencyList, enabled = true, timeoutMs = previewTimeoutMs) {
    const [attempt, setAttempt] = useState(0);
    const request = useMemo(() => ({ calculate }), [...dependencies, attempt, enabled, timeoutMs]);
    const [completed, setCompleted] = useState<{ request: typeof request; value?: T; error?: string }>();
    useEffect(() => {
        if (!enabled) return;
        let current = true;
        void runPreviewCalculation(request.calculate(), () => current, timeoutMs).then(value => {
            if (current) setCompleted({ request, value });
        }).catch(error => {
            if (!current) return;
            console.error("Landfill grading preview calculation failed", error);
            setCompleted({ request, error: error instanceof Error && error.message === previewTimeoutMessage
                ? previewTimeoutMessage : "The grading calculation stopped before it finished." });
        });
        return () => { current = false; };
    }, [request, enabled]);
    const result = completed?.request === request ? completed : undefined;
    const retry = useCallback(() => setAttempt(previous => previous + 1), []);
    return { value: result?.value, error: result?.error, pending: enabled && !result, retry };
}

function PreviewJobStatus({ label, job }: {
    label: string; job: { pending: boolean; error?: string; retry: () => void };
}) {
    if (job.pending) return <ProgressGauge label={label} detail="Checking…" />;
    if (!job.error) return null;
    return <div role="status" style={{whiteSpace:"normal",maxWidth:"100%"}}><p style={{whiteSpace:"normal"}}>{job.error} {label} did not finish. Your draft is unchanged.</p>
        <ActionButton onClick={job.retry}>Retry check</ActionButton></div>;
}

function AdaptiveOutwardPreview({edge,profiles,features,bounds}:{edge:Edge;profiles?:GradingProfiles;features?:readonly PlatFeature[];bounds?:SurveyBounds}) {
    const [open,setOpen]=useState(false);
    const job=usePreviewJob(function*(){
        if (!features || !bounds || !profiles) return undefined;
        return yield* adaptiveOutward(edge,profiles,features,bounds);
    },[edge,profiles,features,bounds],open);
    const plan=job.value;
    const values=plan?.samples.map(s=>s.ratio) ?? [];
    const peak=Math.max(1,...(plan?.limits ?? []));
    const first=plan?.blocked[0];
    return <section style={{whiteSpace:"normal"}}>
        <ActionButton toggle={open} onClick={()=>setOpen(!open)}>Preview varying slopes</ActionButton>
        {open && <>
            <p>Whole edge {edge.index+1} · Changes slope as room narrows. This estimate does not change the saved grade.</p>
            <PreviewJobStatus label="Checking outward space" job={job}/>
            {!job.pending && !job.error && !plan && <p>Conduct a plat survey to measure this edge.</p>}
            {plan && <>
                {first ? <p className={styles.warning}>Whole edge blocked near {first.at.toFixed(1)} m by {first.name}. Even 1:2 needs more room.</p>
                    : <p>Estimated range 1:{Math.min(...values).toFixed(2)} to 1:{Math.max(...values).toFixed(2)}. Terrain and corner checks still required.</p>}
                <svg viewBox="0 0 400 96" style={{width:"100%",height:"96rem"}} aria-label="Outward distance along the edge">
                    <rect width="400" height="96" fill="#20242a"/>
                    {plan.limits.map((v,i)=><rect key={i} x={400*i/plan.limits.length} width={400/plan.limits.length+.1}
                        y={94-90*v/peak} height={90*v/peak} fill="#537584"/>)}
                    {!first && <polyline points={plan.samples.map(p=>400*p.station/edge.length+","+(94-90*p.run/peak)).join(" ")}
                        stroke="#ffce85" strokeWidth={2} fill="none"/>}
                    {plan.blocked.map(b=><rect key={b.at} x={400*b.at/edge.length} width={400*plan.step/edge.length} y="0" height="96" fill="#df6955"/>)}
                </svg>
                <p>0–{edge.length.toFixed(1)} m along edge · Blue shows available space. {first?"Red marks blocked ground.":"Gold shows the proposed toe."}</p>
            </>}
        </>}
    </section>;
}

function measuredReceivingSpace(work: NonNullable<ReturnType<typeof calculateGradingEarthwork>>,
    grid: GradeTerrainGrid, choices: DefaultGradePlan, features: readonly PlatFeature[] = []) {
    const buildings = features.filter(f => f.kind === 13);
    const cellRadius = Math.hypot(...grid.step) / 2;
    const occupied = new Map<number,number[]>();
    const volumes = new Map<number, number>();
    for (const [index, grade] of Object.entries(choices))
        if (grade.treatment === "inward" || grade.treatment === "hybrid") volumes.set(+index, 0);
    for (const { x, z, edge, units } of work.changes) {
        const row = occupied.get(z);
        if (row) row.push(x); else occupied.set(z,[x]);
        if (volumes.has(edge)) volumes.set(edge, volumes.get(edge)! - units * work.unitVolume);
    }
    for (const row of occupied.values()) row.sort((a,b)=>a-b);
    const terrainClear = ([x, z]: MapPoint, radius: number) => {
        // ReviewOutwardGround protects the entire cell under a mound, including its toe.
        if (moundHitsPlat([x,z], radius + cellRadius, buildings, 4)) return false;
        const [dx, dz] = grid.step;
        const px = x - grid.origin[0], pz = z - grid.origin[1];
        for (let j = Math.ceil((pz - radius) / dz); j <= Math.floor((pz + radius) / dz); j++) {
            const row=occupied.get(j);
            if (!row) continue;
            const span=Math.sqrt(Math.max(0,radius*radius-(j*dz-pz)**2));
            let lo=0,hi=row.length;
            while(lo<hi){const mid=(lo+hi)>>>1;if(row[mid]*dx<=px-span)lo=mid+1;else hi=mid;}
            if(lo<row.length && row[lo]*dx<px+span)return false;
        }
        return true;
    };
    return { volumes, terrainClear };
}

// Increase only the ends facing each other. Keep player slopes and the remote ends fixed.
// Visit pairs in descending total length, validating complete plans on the survey grid.
function* fitStraightEnds(seed: DefaultGradePlan, survey: DraftSurvey, outline: MapPoint[], edges: Edge[],
    features: readonly PlatFeature[], bounds: SurveyBounds | undefined, rejected?: ReadonlyMap<string, DefaultGradePlan>) {
    let plan = seed;
    if (!bounds || !survey.profiles?.terrain || Object.values(seed).some(g => !["outward","hybrid","keep"].includes(g.treatment))) return seed;
    // An isolated return belongs to its own shoulder. Never bridge the fixed side.
    for (const edge of edges) {
        const i = edge.index, count = sectionCount(edge);
        const fixed = (j: number) => (plan[(j + edges.length) % edges.length]?.treatment ?? "keep") === "keep";
        for (const left of [true, false]) {
            const grade = plan[i];
            if (!grade?.section || !grade.ratio || !fixed(i + (left ? -1 : 1))) continue;
            const [from, to] = grade.section;
            if (left ? from === 0 : to === count) continue;
            yield;
            const section: EdgeSection = left ? [0,to] : [from,count];
            const next = {...grade, section};
            const test = {...plan,[i]:next};
            if (rejected?.has(encodeChoices("",test,edges.length)) ||
                platBlockers(edge,next,survey.cells,features,survey.profiles).length) continue;
            const review = calculatePreviewMinimums(outline,edges,test,survey.profiles,features,bounds);
            if (Object.keys(test).some(k => review.checks[+k].some(distanceCheckFails))) continue;
            const work = yield* sampleGradingEarthwork(outline,edges,test,survey.profiles,features,bounds,undefined,undefined,true);
            if (!work?.changes.length || work.blockers.length ||
                edges.some(e => test[e.index]?.ratio && measuredFenceCheck(e,work,survey.profiles,features).issue)) continue;
            if (grade.treatment === "hybrid" && !measuredHybridWork(work.changes,i)) continue;
            plan = test;
        }
    }
    for (const a of edges) {
        const b = edges[(a.index + 1) % edges.length];
        const l = plan[a.index], r = plan[b.index];
        if (l?.treatment !== "outward" || r?.treatment !== "outward" || !l.section || !r.section || !l.ratio || !r.ratio) continue;
        const [first, end] = l.section, [start, last] = r.section;
        const na = sectionCount(a), nb = sectionCount(b);
        if (end >= na || start < 1) continue;
        const options = function* (edge: Edge, grade: EdgeChoice, count: number, left: boolean) {
            const result: EdgeChoice[] = [];
            const samples = survey.profiles?.terrain?.[2][edge.index];
            if (!samples) return [grade];
            yield* prepareTerrainStationIndex(samples);
            for (let k = left ? na - 1 : 1; left ? k > end : k < start; k += left ? -1 : 1) {
                yield;
                const section: EdgeSection = left ? [first,k] : [k,last];
                const next = { ...grade, section };
                if (platBlockers(edge, next, survey.cells, features, survey.profiles).length) continue;
                const fit = yield* sampleOutwardCrest(samples, section[0]*edge.length/count, section[1]*edge.length/count,
                    grade.ratio!, Math.max(...survey.profiles!.terrain![3]!.step), survey.profiles!.terrain![3]!.surveyRun);
                if (fit.complete) result.push(next);
            }
            return [...result,grade];
        };
        const left = yield* options(a,l,na,true), right = yield* options(b,r,nb,false);
        const pairs = left.flatMap(x => right.map(y => ({x,y,gain:(x.section![1]-end)*a.length/na+(start-y.section![0])*b.length/nb})));
        pairs.sort((x,y) => y.gain - x.gain);
        for (const {x,y,gain} of pairs) {
            yield;
            if (gain <= 0) break;
            const test = {...plan,[a.index]:x,[b.index]:y};
            if (rejected?.has(encodeChoices("",test,edges.length))) continue;
            const work = yield* sampleGradingEarthwork(outline,edges,test,survey.profiles,features,bounds,undefined,undefined,true);
            if (!work?.changes.length || work.blockers.length) continue;
            if ([a,b].some(edge => measuredFenceCheck(edge,work,survey.profiles,features).issue)) continue;
            plan = test;
            break;
        }
    }
    return plan;
}

// Test all equally long alternatives before shortening. Generate lazily so the
// frame scheduler can stop as soon as terrain and the fence both fit.
function* longestSpans(ranges: readonly EdgeSection[], minimum: number): Generator<EdgeSection> {
    const sorted = [...ranges].sort(([a], [b]) => a - b);
    for (let span = sorted.reduce((n, [a,b]) => Math.max(n, b-a), 0); span >= Math.max(1, minimum); span--) {
        let last = -1;
        for (const [from, to] of sorted)
            for (let start = Math.max(last + 1, from); start + span <= to; start++) {
                last = start;
                yield [start, start + span];
            }
    }
}

type RecommendationScreen = {
    limited?: boolean;
    clear: Map<string, EdgeSection[]>;
    surveyed: Map<string, EdgeSection[]>;
    work: Map<string, ReturnType<typeof calculateGradingEarthwork>>;
};

function* recommendedGradePlan(survey: DraftSurvey, outline: MapPoint[], edges: Edge[],
    features: readonly PlatFeature[], bounds: SurveyBounds | undefined, previewOnly: boolean,
    frontageEdges: readonly number[] | undefined, rejected: ReadonlyMap<string, DefaultGradePlan>,
    screening: RecommendationScreen, seed?: DefaultGradePlan, extended = false): Generator<void, DefaultGradePlan> {
    if (!seed) screening.limited = false;
    const terrain = survey.profiles?.terrain;
    if (!terrain?.[3] || !bounds) return {};
    const grid = terrain[3];
    const curved = curveRuns(edges);
    for (const { index } of edges) {
        if (curved.has(index)) continue;
        const samples = terrain[2][index];
        if (samples) yield* prepareTerrainStationIndex(samples);
    }
    const steepness = [...ratios].reverse();
    const rankedEdges = edges.filter(edge => !curved.has(edge.index) && !frontageEdges?.includes(edge.index))
        .sort((a, b) => b.length - a.length || a.index - b.index);
    const shoulderChoice = (treatment: "outward" | "hybrid", ratio: number): EdgeChoice =>
        ({ treatment, width: 16, receiver: "near", ratio });
    const sectionKey = (edge: Edge, grade: EdgeChoice) => `${edge.index}/${grade.treatment}/${grade.ratio}`;
    const clearShoulders = (edge: Edge, grade: EdgeChoice) => {
        const key = sectionKey(edge, grade);
        const existing = screening.clear.get(key);
        if (existing) return existing;
        const usable = clearShoulderSections(edge,grade,survey,features);
        screening.clear.set(key, usable);
        return usable;
    };
    const measureOutward = function* (edge: Edge, grade: EdgeChoice) {
        const count = sectionCount(edge);
        const [start, end] = grade.section ?? [0, count];
        const spacing = edge.length / count;
        return yield* sampleOutwardCrest(terrain[2][edge.index] ?? [], start * spacing, end * spacing,
            grade.ratio!, Math.max(...grid.step), grid.surveyRun);
    };
    const fitsOutward = function* (edge: Edge, grade: EdgeChoice) {
        return (yield* measureOutward(edge, grade)).complete;
    };
    const meetsMinimums = (plan: Record<number, EdgeChoice>) => {
        const result = calculatePreviewMinimums(outline, edges, plan, survey.profiles, features, bounds);
        return Object.keys(plan).every(index => !result.checks[+index].some(distanceCheckFails));
    };
    const planKey = (plan: DefaultGradePlan) => encodeChoices("", plan, outline.length);
    const wasRejected = (plan: DefaultGradePlan) => rejected.has(planKey(plan));
     const measurePlan = function* (plan: DefaultGradePlan, connectOutward = true) {
        const key = `${connectOutward}/${planKey(plan)}`;
        if (screening.work.has(key)) return screening.work.get(key);
        const result = yield* sampleGradingEarthwork(outline, edges, plan, survey.profiles, features, bounds,
            undefined, undefined, connectOutward);
        if (screening.work.size >= 32) screening.work.delete(screening.work.keys().next().value!);
        screening.work.set(key, result);
        return result;
    };
    const trimmedSections = (edge: Edge, grade: EdgeChoice): EdgeSection[] => {
        const count = sectionCount(edge);
        return clearShoulders(edge, grade)
            .map(([start, end]) => [Math.max(0, start), Math.min(count, end)] as EdgeSection)
            .filter(([start, end]) => (end - start) * edge.length / count >= 16)
            .sort((a, b) => (b[1] - b[0]) - (a[1] - a[0]));
    };
    function* surveyedSections(edge: Edge, grade: EdgeChoice): Generator<void, EdgeSection[]> {
        const keyForGrade = sectionKey(edge, grade);
        const existing = screening.surveyed.get(keyForGrade);
        if (existing) return existing;
        const sections = trimmedSections(edge, grade);
        if (grade.treatment === "inward") return sections;
        const fits: EdgeSection[] = [];
        const spacing = edge.length / sectionCount(edge);
        const surveyed = new Set<string>();
        while (sections.length) {
            yield;
            const section = sections.shift()!;
            const key = section.join(",");
            if (surveyed.has(key) || (section[1] - section[0]) * spacing < 16) continue;
            surveyed.add(key);
            const choice = { ...grade, section };
            const measurement = grade.treatment === "hybrid" ? measuredHybrid(edge, choice, survey.profiles) :
                yield* measureOutward(edge, choice);
            if (measurement?.complete) {
                fits.push(section);
                continue;
            }
            // An unmeasured strip only rules out intervals crossing it. Retest each usable side on its own.
            let start = section[0];
            for (const [from, to] of measurement?.missing ?? []) {
                const end = Math.min(section[1], Math.floor(from / spacing + 1e-6));
                if (end > start && end < section[1]) sections.push([start, end]);
                start = Math.max(start, Math.ceil(to / spacing - 1e-6));
            }
            if (start > section[0] && start < section[1]) sections.push([start, section[1]]);
        }
        fits.sort(([a, b], [c, d]) => (d - c) - (b - a) || a - c);
        screening.surveyed.set(keyForGrade, fits);
        return fits;
    }
    const longestFirst = (a: Edge, b: Edge) => b.length - a.length || a.index - b.index;
    const inwardEdges = edges.filter(edge=>!curved.has(edge.index)).sort(longestFirst);
    function* extend(plan: DefaultGradePlan, treatments: readonly ("outward" | "hybrid" | "inward")[], bounded = false, onFit?: (plan:DefaultGradePlan)=>void, focus?: Edge): Generator<void, DefaultGradePlan> {
        if (previewOnly) return plan;
        // Focus jobs share a wall-clock deadline. Spend each expensive terrain
        // check on a distinct slope before revisiting alternate subsections.
        const attempted=new Map<number,number>();
        const maxChecks=focus ? 4 : 2;
        const reasons=new Set<string>();
        for (const treatment of treatments) {
            // After the broad outward pass, establish a feasible short run
            // before spending the fallback budget on shallow alternatives.
            const order=bounded && focus ? [...(seed ? [4,2] : [2,4]),...steepness.filter(r=>r!==2 && r!==4)] : steepness;
            for (const ratio of order) {
                for (const edge of focus ? [focus] : treatment === "inward" ? inwardEdges : rankedEdges) {
                    yield;
                    if (plan[edge.index]) continue;
                    if (bounded && (attempted.get(edge.index)??0)>=maxChecks) continue;
                    const base: EdgeChoice = treatment === "inward"
                        ? { treatment, width: 16, receiver: "interior", ratio }
                        : shoulderChoice(treatment, ratio);
                    const needTrim = treatment === "inward" && (platBlockers(edge,base,survey.cells,features,survey.profiles).length ||
                        slopeOutsideSurvey(outline,getZones([edge],{[edge.index]:base},survey.cells,survey.profiles),grid.surveyRun));
                    const spans = needTrim ? yield* cachedInward(edge,base) :
                        treatment === "inward" ? [undefined] :
                        longestSpans(yield* surveyedSections(edge, base), Math.ceil(16 * sectionCount(edge) / edge.length));
                    let trials=0;
                    const before=(edge.index+edges.length-1)%edges.length;
                    const after=(edge.index+1)%edges.length;
                    const previous=curved.get(before)?.first ?? before;
                    const following=curved.get(after)?.first ?? after;
                    const priorChecks=attempted.get(edge.index)??0;
                    const sections: (EdgeSection | undefined)[] = [...spans];
                    // The first pass already tried full-length sections. Probe a
                    // shorter central cut to leave elbow room for nearby banks.
                    if(seed && treatment==="inward" && sections.length){
                        const n=sectionCount(edge);
                        const [lo,hi]=sections[0]??[0,n];
                        const inset=Math.max(1,Math.floor((hi-lo)*.2));
                        if((hi-lo-2*inset)*edge.length/n>=16)sections.unshift([lo+inset,hi-inset]);
                    }
                    let retryFence = false;
                    for (let pos=0;pos<sections.length;pos++) {
                        let section=sections[pos];
                        yield;
                        if(bounded && !retryFence && ((focus && (attempted.get(edge.index)??0)>priorChecks) || ++trials>2 || (attempted.get(edge.index)??0)>=maxChecks)) break;
                        const retried=retryFence;
                        retryFence=false;
                        if(bounded){
                            const prev=plan[previous], next=plan[following];
                            // Match the straight batch's initial return spacing. Keep the
                            // conservative gap beside a curve or after native rejection.
                            const margin=(idx:number)=>focus && !rejected.size && !curved.has(idx)
                                && edge.length>=32 && edges[idx].length>=32 ? 1 : 2;
                            const n=sectionCount(edge);
                            const a=Math.max(section?.[0]??0,prev?margin(before):0), b=Math.min(section?.[1]??n,next?n-margin(after):n);
                            if((b-a)*edge.length/n<16) continue;
                            if(prev||next) section=[a,b];
                        }
                        const grade = { ...base, section };
                        if (needTrim && slopeOutsideSurvey(outline,getZones([edge],{[edge.index]:grade},survey.cells,survey.profiles),grid.surveyRun)) continue;
                        if (platBlockers(edge, grade, survey.cells, features, survey.profiles).length) continue;
                        const trial = { ...plan, [edge.index]: grade };
                        if(seed && extended && survey.profiles && treatment!=="inward"){
                            // The new shoulder changes the return reserve on both neighbors.
                            let fits=true;
                            for(const bank of [edges[before],edge,edges[after]]){
                                const g=trial[bank.index];
                                if(!g || (g.treatment!=="outward" && g.treatment!=="hybrid"))continue;
                                const n=sectionCount(bank);
                                const {low,high}=shoulderBounds(edges,trial,bank,g,survey.profiles);
                                const a=Math.max(low,g.section?.[0]??0),b=Math.min(high,g.section?.[1]??n);
                                if((b-a)*bank.length/n<16){fits=false;break;}
                                if(a!==(g.section?.[0]??0)||b!==(g.section?.[1]??n))
                                    trial[bank.index]={...g,section:[a,b]};
                            }
                            if(!fits)continue;
                        }
                        if (!meetsMinimums(trial)) {reasons.add("minimum distances");continue;}
                        if(bounded) attempted.set(edge.index,(attempted.get(edge.index)??0)+1);
                        const work = yield* measurePlan(trial);
                        if (!work?.changes.length || work.blockers.length) {reasons.add(work?.blockers[0]||"no terrain change");continue;}
                        const exterior = edges.filter(({ index }) => trial[index] && trial[index].treatment !== "inward");
                        const problem=exterior.find(bank => measuredFenceCheck(bank, work, survey.profiles, features).issue ||
                            trial[bank.index].treatment === "hybrid" && !measuredHybridWork(work.changes, bank.index));
                        if(problem){
                            const check=measuredFenceCheck(problem,work,survey.profiles,features);
                            reasons.add("Edge "+(problem.index+1)+" "+(check.issue || "missing hybrid cut"));
                            // Recalculate the entire candidate once with only the conflicting return inset.
                            if(!retried && focus && extended && problem.index===edge.index && check.issue && "trimStart" in check && (check.trimStart||check.trimEnd)){
                                const n=sectionCount(edge);
                                const [a,b]=trial[edge.index].section??[0,n];
                                const lo=a+(check.trimStart?1:0), hi=b-(check.trimEnd?1:0);
                                if((hi-lo)*edge.length/n>=16){
                                    sections.splice(pos+1,0,[lo,hi]);
                                    retryFence=true;
                                }
                            }
                            continue;
                        }
                        const measured = measuredReceivingSpace(work, grid, trial, features);
                        const volume = measured.volumes.get(edge.index) ?? 0;
                        if (treatment === "inward" && volume < .5) {reasons.add("no cut");continue;}
                        const zones = getZones(edges, trial, survey.cells, survey.profiles);
                        const layouts = volume >= .5 ? preferredLayouts(yield* sampleMoundLayouts(outline, edge, grade, volume,
                            zones, features, [], treatment === "inward" ? 7 : 0, false, undefined, measured.terrainClear,
                            seed ? ["central","plateau",2,3,4,5] : undefined, !!seed)) : [undefined];
                        let accepted: DefaultGradePlan | undefined;
                        for (const inwardLayout of layouts) {
                            const candidate = { ...trial, [edge.index]: { ...trial[edge.index], inwardLayout } };
                            if (wasRejected(candidate)) continue;
                            const mounds = yield* sampleDraftMounds(outline, edges, candidate, zones, survey.profiles, features, 0, measured);
                            if ([...measured.volumes].every(([index, amount]) => amount < .5 || !!mounds[index]?.length)) {
                                accepted = candidate;
                                break;
                            }
                        }
                        if (accepted) { if(focus)return accepted; plan = accepted; onFit?.(plan); if(bounded) yield; break; }
                        reasons.add("mound fit");
                    }
                }
            }
        }
        if(focus && extended)trigger("landfillLifecycle","gradeTrace",("fit edge="+(focus.index+1)+" "+treatments[0]+" "+([...reasons].join("; ")||"no clear interval")).slice(0,275));
        return plan;
    }
    function* cachedInward(edge:Edge,grade:EdgeChoice) {
        const key=sectionKey(edge,grade);
        const cached=screening.surveyed.get(key);
        if(cached)return cached;
        const ranges=yield* inwardRanges(edge,grade,outline,survey.cells,features,survey.profiles);
        screening.surveyed.set(key,ranges);
        return ranges;
    }
    // Preserve suspended jobs when a phase yields time to the next treatment.
    // Edge measurements survive additions, whole-plan answers require the same plan.
    type Kind="outward"|"hybrid"|"inward";
    type Job={edge:Edge,kind:Kind,base:DefaultGradePlan,work:Generator<void,DefaultGradePlan>};
    const pending:Job[]=[];
    const checked=new Set<string>();
    function* spend(best:DefaultGradePlan,until:number,kind?:Kind):Generator<void,DefaultGradePlan>{
        while(Date.now()<until){
            const index=pending.findIndex(j=>!kind||kind===j.kind);
            if(index<0)break;
            const job=pending.splice(index,1)[0], id=job.edge.index;
            if(best[id])continue;
            if(job.base!==best){
                job.base=best;
                job.work=extend(best,[job.kind],true,undefined,job.edge);
            }
            const key=job.kind+"/"+id+"/"+planKey(best);
            if(checked.has(key))continue;
            const deadline=Math.min(until,Date.now()+3500);
            let r=job.work.next();
            while(!r.done && Date.now()<deadline){yield;r=job.work.next();}
            if(!r.done)pending.push(job);
            else{
                checked.add(key);
                if(r.value[id])best=r.value;
                trigger("landfillLifecycle","gradeTrace","checked "+job.kind+" edge="+(id+1)+(best[id]?" fitted":" no fit in candidates"));
            }
            yield;
        }
        return best;
    }
    function* expand(seedPlan: DefaultGradePlan, searchEnd: number): Generator<void, DefaultGradePlan> {
            let best=seedPlan;
            const remaining=inwardEdges.filter(e=>!best[e.index]);
            const start=Date.now();
            for(const kind of ["outward","hybrid","inward"] as const){
                const eligible=remaining.filter(e=>!best[e.index] &&
                    (kind==="inward" || !frontageEdges?.includes(e.index)));
                const until=Math.min(searchEnd, Date.now()+(seed
                    ? extended ? (kind==="outward"?7000:kind==="hybrid"?10000:19000) : (kind==="outward"?1150:kind==="hybrid"?1450:11000)
                    : (kind==="outward"?700:kind==="hybrid"?1900:5300)));
                if(seed && kind==="inward") eligible.sort((a,b)=>Number(frontageEdges?.includes(b.index)??false)-Number(frontageEdges?.includes(a.index)??false));
                if(seed && extended){
                    for(const edge of eligible)pending.push({edge,kind,base:best,work:extend(best,[kind],true,undefined,edge)});
                    best=yield* spend(best,Math.min(searchEnd,start+(kind==="outward"?15000:kind==="hybrid"?30000:50000)),kind);
                    continue;
                }
                const jobs=eligible.map(edge=>({edge,base:best,work:extend(best,[kind],true,undefined,edge)}));
                while(jobs.length && Date.now()<until){
                    const job=jobs.shift()!;
                    if(job.base!==best){
                        job.base=best;
                        job.work=extend(best,[kind],true,undefined,job.edge);
                    }
                    // Give a measured extension time to finish before restarting
                    // neighboring jobs. Yield to the frame scheduler throughout.
                    const turnEnd=Math.min(until,Date.now()+(seed?(extended?4500:2600):0));
                    let result=job.work.next();
                    while(seed && !result.done && Date.now()<turnEnd){
                        yield;
                        result=job.work.next();
                    }
                    if(!result.done)jobs.push(job);
                    else if(result.value[job.edge.index]){
                        best=result.value;
                        if(seed)trigger("landfillLifecycle","gradeTrace","extended "+kind+" edge="+(job.edge.index+1));
                    }
                    yield;
                }
                if(jobs.length) screening.limited=true;
                if(seed)trigger("landfillLifecycle","gradeTrace","coverage "+kind+" remainingJobs="+jobs.length+" unfinishedEdges="+jobs.map(j=>j.edge.index+1).join(",")+" groups="+Object.keys(best).length);
            }
            return extended && seed ? yield* spend(best,searchEnd) : best;
    }
    if(seed){
            // Keep curves as-is during the straight search. Only spend the
            // remaining time on a full bend, without removing a fitted flank.
            const searchEnd=Date.now()+(extended?75000:13200);
            let best=yield* expand(seed,Math.min(searchEnd,Date.now()+(extended?63000:7300)));
            const bends=edges.filter(e=>e.curve?.first===e.index && e.curve.length>=16 && !best[e.index]);
            const curveEnd=extended?searchEnd:Math.min(searchEnd,Date.now()+6000);
            for(const edge of bends){
                const arc=edge.curve!;
                if(Array.from(rejected.values()).filter(p=>p[edge.index]?.treatment==="inward").length>=2)continue;
                const trace=(reason:string)=>trigger("landfillLifecycle","gradeTrace",("bend "+(edge.index+1)+"-"+(arc.last+1)+" "+reason).slice(0,275));
                const before=edges[(edge.index+edges.length-1)%edges.length], after=edges[(arc.last+1)%edges.length];
                const adjacent={...best};
                let fits=true;
                for(const side of [before,after]){
                    const g=adjacent[side.index];
                    if(!g || g.treatment==="inward")continue;
                    const n=sectionCount(side);
                    const a=Math.max(g.section?.[0]??0,side===after?1:0);
                    const b=Math.min(g.section?.[1]??n,n-(side===before?1:0));
                    if((b-a)*side.length/n<16){
                        // Trade a shorter flank only if the complete bend passes all checks.
                        if(Object.keys(adjacent).length < Object.keys(best).length ||
                            arc.length <= (g.section ? g.section[1]-g.section[0] : n)*side.length/n){
                            fits=false;trace("keep fitted flank");break;
                        }
                        trace("try bend in place of short edge "+(side.index+1));
                        delete adjacent[side.index];
                        continue;
                    }
                    adjacent[side.index]={...g,section:[a,b]};
                }
                if(!fits)continue;
                function* fitBend():Generator<void,DefaultGradePlan|undefined>{
                    for(const ratio of [4,3,2]){
                        const grade:EdgeChoice={treatment:"inward",ratio,width:16,receiver:"interior"};
                        const trial={...adjacent,[edge.index]:grade};
                        const work=yield* measurePlan({[edge.index]:grade});
                        if(!work || work.blockers.length){trace("1:"+ratio+" "+(work?.blockers.join(",")??"missing terrain"));continue;}
                        const measured=measuredReceivingSpace(work,grid,trial,features);
                        const volume=measured.volumes.get(edge.index)??0;
                        if(volume<.5){trace("no measured cut");continue;}
                        const zones=getZones(edges,trial,survey.cells,survey.profiles);
                        const layouts=yield* sampleMoundLayouts(outline,edge,grade,volume,zones,features,[],7,false,undefined,
                            measured.terrainClear,["central","plateau",2,3,4,5],true);
                        for(const inwardLayout of layouts.keys()){
                            const plan={...trial,[edge.index]:{...grade,inwardLayout}};
                            if(!wasRejected(plan) && meetsMinimums(plan)){
                                const full=yield* measurePlan(trial);
                                if(full && !full.blockers.length){
                                    if(Object.values(adjacent).some(g=>g.inwardLayout)){
                                        const space=measuredReceivingSpace(full,grid,plan,features);
                                        const mounds=yield* sampleDraftMounds(outline,edges,plan,zones,survey.profiles,features,0,space);
                                        if([...space.volumes].some(([i,v])=>v>=.5&&!mounds[i]?.length))continue;
                                    }
                                    trace("fitted 1:"+ratio+" layout="+inwardLayout);return plan;}
                                trace("combined "+(full?.blockers.join(",")??"missing terrain"));break;
                            }
                        }
                        if(!layouts.size)trace("no receiver 1:"+ratio);
                    }
                }
                const job=fitBend();
                trace("start budget="+(curveEnd-Date.now()));
                while(Date.now()<curveEnd){
                    const result=job.next();
                    if(result.done){if(result.value)best=result.value;break;}
                    yield;
                }
                if(Date.now()>=curveEnd){screening.limited=true;trace("budget reached");}
            }
            if(extended){
                best=yield* spend(best,searchEnd);
                const left=pending.filter(j=>!best[j.edge.index]);
                if(left.length)screening.limited=true;
                trigger("landfillLifecycle","gradeTrace","extended checks="+checked.size+" unfinished="+left.map(j=>j.kind+":"+(j.edge.index+1)).join(","));
            }
            return best;
    }
    if (!previewOnly) {
        const atNode = function* (edge: Edge, endOfEdge: boolean) {
            const count = sectionCount(edge);
            const candidates: (EdgeChoice & { ratio: number; section: EdgeSection })[] = [];
            for (const ratio of steepness) {
                yield;
                const grade = shoulderChoice("outward", ratio);
                for (const section of clearShoulders(edge, grade)) {
                    if (endOfEdge ? section[1] !== count : section[0] !== 0) continue;
                    const candidate = { ...grade, ratio, section };
                    // The corner solver owns the last stations. Requiring a separate
                    // straight-bank crest there rejects valid joined shoulders.
                    candidates.push(candidate);
                }
            }
            return candidates;
        };
        function* findConnectedPair() {
            const pairs: { plan: Record<number, EdgeChoice>; gentlest: number; sum: number; span: number }[] = [];
            for (const outgoing of edges) {
                const incoming = edges[(outgoing.index + edges.length - 1) % edges.length];
                if (curved.has(outgoing.index) || curved.has(incoming.index) ||
                    frontageEdges?.includes(outgoing.index) || frontageEdges?.includes(incoming.index)) continue;
                const rightChoices = yield* atNode(outgoing, false);
                if (!rightChoices.length) continue;
                for (const left of (yield* atNode(incoming, true))) for (const right of rightChoices) {
                    const span = (left.section[1] - left.section[0]) * incoming.length / sectionCount(incoming) +
                        (right.section[1] - right.section[0]) * outgoing.length / sectionCount(outgoing);
                    pairs.push({ plan: { [incoming.index]: left, [outgoing.index]: right },
                        gentlest: Math.min(left.ratio, right.ratio), sum: left.ratio + right.ratio, span });
                }
            }
            pairs.sort((a, b) => b.gentlest - a.gentlest || b.sum - a.sum || b.span - a.span);
            let partial: typeof pairs[number] | undefined;
            let bestReach = 0;
            for (const pair of pairs) {
                yield;
                if (partial && (pair.gentlest !== partial.gentlest || pair.sum !== partial.sum || pair.span < partial.span)) break;
                if (wasRejected(pair.plan)) continue;
                const review = calculatePreviewMinimums(outline, edges, pair.plan, survey.profiles, features, bounds);
                if (Object.keys(pair.plan).some(index => review.checks[+index].some(distanceCheckFails))) continue;
                const join = review.exteriorTransitions.find(j => !j.needsDifferentSections && j.status !== "as-is");
                if (!join) continue;
                if (join.status === "full") return pair.plan;
                const reach = join.runs[0] + join.runs[1];
                if (reach > bestReach) {
                    bestReach = reach;
                    partial = pair;
                }
            }
            return partial?.plan;
        }
        // Large outlines: fit longest clear runs as a batch. Only pay for a
        // detailed grid pass on the shortlist. Fall back to smaller batches
        // if the joint fence or measured earthwork cannot be validated.
        if (rankedEdges.length >= 8 || features.length > 900) {
            const searchEnd=Date.now()+(extended?60000:12800);
            const batch: DefaultGradePlan = {};
            for (const edge of rankedEdges) {
                for (const ratio of steepness) {
                    yield;
                    const grade = shoulderChoice("outward",ratio);
                    const count=sectionCount(edge), spacing=edge.length/count;
                    const section = trimmedSections(edge,grade).find(([a,b])=>{
                        const fit=outwardCrest(terrain[2][edge.index] ?? [],a*spacing,b*spacing,ratio,grid.surveyRun ?? 48);
                        return fit && fit.reach > 0;
                    });
                    if (!section) continue;
                    const next = {...grade,section};
                    if (!meetsMinimums({[edge.index]:next})) continue;
                    batch[edge.index]=next;
                    break;
                }
            }
            // Keep a validated incumbent. A bad return or a bad station only
            // removes its own edge from a batch, never its healthy siblings.
            let best: DefaultGradePlan = {};
            const straightRejections=Array.from(rejected.values()).filter(plan=>!edges.some(e=>e.curve && plan[e.index])).length;
            const deadline = Math.min(searchEnd-5300,Date.now()+(straightRejections?3800:7000));
            const explore = function* () {
                for (const pass of [0, 1, 2]) {
                    const pool: DefaultGradePlan = {};
                    for (const edge of rankedEdges) {
                        const i=edge.index;
                        if(best[i] || !batch[i]) continue;
                        if(straightRejections>=2 && rankedEdges.some(other=>pool[other.index] && (Math.abs(other.index-i)===1 || Math.abs(other.index-i)===edges.length-1))) continue;
                        yield;
                        if(!pass) { pool[i]=batch[i]; continue; }
                        const ratio=Math.min(batch[i].ratio!,pass===1?5:2);
                        const grade=shoulderChoice("outward",ratio);
                        const count=sectionCount(edge);
                        for(const [a,b] of trimmedSections(edge,grade)){
                            const margin=Math.min(pass,Math.floor((b-a-Math.ceil(16*count/edge.length))/2));
                            if(margin<0) continue;
                            const section:EdgeSection=[a+margin,b-margin];
                            if(!outwardCrest(terrain[2][i]??[],section[0]*edge.length/count,section[1]*edge.length/count,ratio,grid.surveyRun??48)?.reach) continue;
                            pool[i]={...grade,section};
                            break;
                        }
                    }
                    const queue=[rankedEdges.filter(e=>pool[e.index])];
                    while(queue.length) {
                        yield;
                        const set=queue.shift()!;
                        if(!set.length) continue;
                        const plan:DefaultGradePlan={...best};
                        for(const e of set) plan[e.index]=pool[e.index];
                        const bad=new Set<number>();
                        for(const e of set){
                            const i=e.index, g=plan[i];
                            // Independent native shoulders need separate fence returns even at
                            // near-straight nodes where projected geometric overlap is zero.
                            const limits=shoulderBounds(edges,plan,e,g,survey.profiles!);
                            const gap=(neighbor:number)=>straightRejections ? 2 : Math.min(e.length,edges[neighbor].length)<32 && e.length>=32 ? 3 : 1;
                            const low=Math.max(limits.low,plan[(i+edges.length-1)%edges.length]?gap((i+edges.length-1)%edges.length):0);
                            const high=Math.min(limits.high,sectionCount(e)-(plan[(i+1)%edges.length]?gap((i+1)%edges.length):0));
                            const section:EdgeSection=[Math.max(low,g.section![0]),Math.min(high,g.section![1])];
                            if((section[1]-section[0])*e.length/sectionCount(e)<16) bad.add(i);
                            else plan[i]={...g,section};
                        }
                        for(const e of rankedEdges) if(best[e.index]){
                            const g=best[e.index],{low,high}=shoulderBounds(edges,plan,e,g,survey.profiles!);
                            const before=(e.index+edges.length-1)%edges.length, after=(e.index+1)%edges.length;
                            // Refit both sides of a new junction. A free end has no
                            // fence reservation and cannot veto an unrelated edge.
                            const gap=(neighbor:number)=>straightRejections ? 2 : Math.min(e.length,edges[neighbor].length)<32 && e.length>=32 ? 3 : 1;
                            const start=Math.max(g.section![0],low,plan[before]?gap(before):0);
                            const end=Math.min(g.section![1],high,sectionCount(e)-(plan[after]?gap(after):0));
                            if((end-start)*e.length/sectionCount(e)<16){
                                if(start>g.section![0])bad.add(before);
                                if(end<g.section![1])bad.add(after);
                            }else if(start!==g.section![0] || end!==g.section![1]){
                                plan[e.index]={...g,section:[start,end]};
                            }
                        }
                        if(!bad.size && !wasRejected(plan)){
                            const minima=calculatePreviewMinimums(outline,edges,plan,survey.profiles,features,bounds);
                            for(const e of set) if(minima.checks[e.index].some(distanceCheckFails)) bad.add(e.index);
                            if(!bad.size && Object.keys(best).every(k=>!minima.checks[+k].some(distanceCheckFails))){
                                const work=yield* measurePlan(plan);
                                if(work?.changes.length){
                                    for(const row of work.perEdge) if(row.blockers.length) bad.add(row.edge);
                                    const built=new Set(work.changes.filter(c=>c.region===1||c.region===3).map(c=>c.edge));
                                    for(const e of rankedEdges) if(plan[e.index] && !bad.has(e.index)){
                                        yield;
                                        if(!built.has(e.index)||measuredFenceCheck(e,work,survey.profiles,features).issue) bad.add(e.index);
                                    }
                                    let bytes=23;
                                    for(const {x,z,edge,region,units} of work.changes) bytes+=[x,z,edge,region,units].join(",").length+1;
                                    if(!bad.size && !work.blockers.length && bytes<=(Object.keys(plan).length>1?480000:360000)){
                                        best=plan;
                                        continue;
                                    }
                                }
                            }
                        }
                        const good=set.filter(e=>!bad.has(e.index));
                        if(good.length && good.length<set.length) queue.unshift(good);
                        else if(set.length>1){
                            const mid=Math.ceil(set.length/2);
                            queue.push(set.slice(0,mid),set.slice(mid));
                        }
                    }
                }
            };
            for(const step of explore()){
                yield step;
                if(Date.now()>=deadline && Object.keys(best).length) break;
            }
            // Reserve the whole bend as-is until all straight treatments have had a turn.
            best=yield* expand(best,searchEnd);
            if(Object.keys(best).length) return best;
        }
        // Screen every outward edge against mapped obstacles before reading detailed profiles.
        for (const edge of rankedEdges) {
            for (const ratio of steepness) {
                yield;
                clearShoulders(edge, shoulderChoice("outward", ratio));
            }
        }
        const pair = yield* findConnectedPair();
        const coverage = (plan: DefaultGradePlan) => Object.entries(plan).reduce((total, [key, grade]) => {
            const edge = edges[+key];
            const fraction = grade.section ? (grade.section[1] - grade.section[0]) / sectionCount(edge) : 1;
            return total + (grade.treatment === "keep" ? 0 : edge.length * fraction);
        }, 0);
        const separate: DefaultGradePlan = {};
        for (const edge of rankedEdges) {
            let candidate: EdgeChoice | undefined;
            for (const ratio of steepness) {
                const grade = shoulderChoice("outward", ratio);
                yield;
                for (const section of longestSpans(yield* surveyedSections(edge, grade), Math.ceil(16 * sectionCount(edge) / edge.length))) {
                    yield;
                    const choice = { ...grade, section };
                    const single = { [edge.index]: choice };
                    if (wasRejected(single) || platBlockers(edge, choice, survey.cells, features, survey.profiles).length || !meetsMinimums(single)) continue;
                    const work = yield* measurePlan(single);
                    if (!work?.changes.length || work.blockers.length ||
                        measuredFenceCheck(edge, work, survey.profiles, features).issue) continue;
                    candidate = choice;
                    break;
                }
                if (candidate) break;
            }
            if (candidate) separate[edge.index] = candidate;
        }
        const separatePlans = new Map<string, DefaultGradePlan>();
        const addPlan = (plan: DefaultGradePlan) => separatePlans.set(encodeChoices("", plan, outline.length), plan);
        const dropOne = (plan: DefaultGradePlan) => {
            const keys = Object.keys(plan);
            if (keys.length < 3) return;
            for (const key of keys) {
                const reduced = { ...plan };
                delete reduced[+key];
                addPlan(reduced);
            }
        };
        addPlan(separate);
        dropOne(separate);
        for (const plan of rejected?.values() ?? []) {
            if (Object.entries(plan).every(([key, grade]) => grade.treatment === "outward" && grade.section &&
                grade.section[0] > 0 && grade.section[1] < sectionCount(edges[+key]))) dropOne(plan);
        }
        const ranked = [...separatePlans.values()].map(plan => {
            const grades = Object.values(plan);
            return { plan, count: grades.length, span: coverage(plan), ratio: Math.min(...grades.map(grade => grade.ratio!)),
                sum: grades.reduce((total, grade) => total + grade.ratio!, 0) };
        }).sort((a, b) => b.count - a.count || b.ratio - a.ratio || b.sum - a.sum || b.span - a.span);
        for (const { plan, count, span } of ranked) {
            yield;
            if (count < 2) break;
            if (pair && count === 2) {
                const grades = Object.values(pair).map(g => g.ratio!);
                const other = Object.values(plan).map(g => g.ratio!);
                const rank = Math.min(...grades) - Math.min(...other) ||
                    grades.reduce((a,b) => a+b, 0) - other.reduce((a,b) => a+b, 0);
                if (rank > 0 || rank === 0 && coverage(pair) >= span) return pair;
            }
            if (wasRejected(plan) || !meetsMinimums(plan)) continue;
            const work = yield* measurePlan(plan);
            if (work && !work.blockers.length &&
                Object.keys(plan).every(edge => !measuredFenceCheck(edges[+edge], work, survey.profiles, features).issue)) {
                const extended = yield* extend(plan, ["outward", "hybrid", "inward"]);
                return yield* fitStraightEnds(extended, survey, outline, edges, features, bounds, rejected);
            }
        }

        if (pair) return pair;
        // Start from a measured edge and only add edges that improve this candidate.
        for (const edge of rankedEdges) {
            const grade = separate[edge.index];
            if (!grade) continue;
            const seed = { [edge.index]: grade };
            if (wasRejected(seed)) continue;
            const expanded = yield* extend(seed, ["outward", "hybrid", "inward"]);
            if (!wasRejected(expanded)) return expanded;
        }

        for (const treatment of ["outward", "hybrid"] as const) {
            for (const ratio of steepness) {
                const alternatives: { edge: Edge; section: EdgeSection; length: number }[] = [];
                const queued = new Set<string>();
                const enqueue = (edge: Edge, section: EdgeSection) => {
                    const length = (section[1] - section[0]) * edge.length / sectionCount(edge);
                    const key = `${edge.index}:${section.join(",")}`;
                    if (length < 16 || queued.has(key)) return;
                    queued.add(key);
                    alternatives.push({ edge, section, length });
                };
                const longestFirst = () => alternatives.sort((a, b) => b.length - a.length || a.edge.index - b.edge.index);
                for (const edge of rankedEdges) {
                    yield;
                    const grade = shoulderChoice(treatment, ratio);
                    const count = sectionCount(edge);
                    const clear = yield* surveyedSections(edge, grade);
                    const sections = new Map(clear.map(section => [section.join(","), section]));
                    for (const plan of rejected?.values() ?? []) {
                        const previous = plan[edge.index];
                        if (Object.keys(plan).length !== 1 || previous?.treatment !== treatment || previous.ratio !== ratio ||
                            !previous.section) continue;
                        const [start, end] = previous.section;
                        if ((end - start - 1) * edge.length / count < 16 ||
                            !clear.some(([from, to]) => from <= start && end <= to)) continue;
                        const laterStart: EdgeSection = [start + 1, end], earlierEnd: EdgeSection = [start, end - 1];
                        sections.set(laterStart.join(","), laterStart);
                        sections.set(earlierEnd.join(","), earlierEnd);
                    }
                    for (const section of sections.values())
                        enqueue(edge, section);
                }
                longestFirst();
                while (alternatives.length > 0) {
                    yield;
                    const { edge, section } = alternatives.shift()!;
                    const candidate = { ...shoulderChoice(treatment, ratio), section };
                    const plan = { [edge.index]: candidate };
                    if (treatment === "outward" && (wasRejected(plan) || !(yield* fitsOutward(edge, candidate)))) continue;
                    if (!meetsMinimums(plan)) continue;
                    const work = yield* measurePlan(plan);
                    if (!work || work.blockers.length) continue;
                    if (measuredFenceCheck(edge, work, survey.profiles, features).issue) {
                        enqueue(edge, [section[0] + 1, section[1]]);
                        enqueue(edge, [section[0], section[1] - 1]);
                        longestFirst();
                        continue;
                    }
                    if (treatment === "hybrid" && work.wasteSurplus >= .5) {
                        const zones = getZones(edges, plan, survey.cells, survey.profiles);
                        const layouts = yield* sampleMoundLayouts(outline, edge, candidate, work.wasteSurplus, zones, features, [], 7);
                        for (const layout of preferredLayouts(layouts)) {
                            const placed = { [edge.index]: { ...candidate, inwardLayout: layout } };
                            if (!wasRejected(placed)) return yield* extend(placed, ["hybrid", "inward"]);
                        }
                        continue;
                    }
                    if (!wasRejected(plan)) return yield* extend(plan, treatment === "outward" ? ["outward", "hybrid", "inward"] : ["hybrid", "inward"]);
                }
            }
        }
    }

    function preferredLayouts(layouts: ReadonlyMap<InwardLayout, unknown>): InwardLayout[] {
        const rank = (layout: InwardLayout) => layout === "plateau" ? 0 : layout === "central" ? 1 :
            layout === "uniform" ? 0 : layout === "crest" ? 2 : layout === "widePad" ? 8 : layout === "oblongPad" ? 9 : layout + 1;
        return [...layouts.keys()].filter(layout => !previewOnly || (layout !== "plateau" && layout !== "widePad" && layout !== "oblongPad"))
            .sort((a, b) => rank(a) - rank(b));
    }
    let destination: InwardLayout | undefined;
    const inward = yield* sampleRecommendedPlatGrade(inwardEdges, outline, survey.cells, features, survey.profiles, function* (edge, grade, zones) {
        if(curved.has(edge.index)) return false;
        if (grade.treatment !== "inward" || !grade.ratio) return false;
        const plan = { [edge.index]: grade };
        const estimate = estimateEdgeBalance(edge, grade, survey.profiles);
        if (!estimate?.measured || estimate.surplus < .5 || !meetsMinimums(plan)) return false;
        const work = previewOnly ? undefined : yield* measurePlan(plan, false);
        if (!previewOnly && (!work?.surplus || work.blockers.length)) return false;
        const layouts = yield* sampleMoundLayouts(outline, edge, grade, work?.surplus ?? estimate.surplus, zones, features, [], 7);
        const layout = preferredLayouts(layouts).find(inwardLayout => !wasRejected({ [edge.index]: { ...grade, inwardLayout } }));
        if (!layout) return false;
        destination = layout;
        return true;
    });
    return inward ? yield* extend({ [inward.edge]: { ...inward.choice, inwardLayout: destination } }, ["inward"]) : {};
}
type ScreenedChoice = { candidate?: EdgeChoice; blockedBy: readonly PlatFeature[]; conflicts: readonly PlatFeature[];
    sections: EdgeSection[]; wholeEdgeBuildable: boolean; reason?: string };
type ChoiceGroup = "treatment" | "slope" | "section" | "singleMound" | "dispersedMounds";
type SubsectionDraft = { id: number; edge: number; grade: EdgeChoice };
const reviewedSubsectionStyle = { backgroundColor: "#365c42", borderColor: "#91c493", color: "#f2fff3" };
const incompleteApprovalStyle = { backgroundColor: "#8c2034", borderColor: "#ff6c79", color: "#fff1f3" };
const unavailableTooltip = "Unavailable due to site constraints. Click to see why.";
const edgeConstraintHelp = "Consider removing obstacles to enable more configurations. Click an unavailable option to see its specific conflicts, or open the detailed obstacle map.";
const subsectionHelp = "A subsection is a continuous stretch measured from the edge’s first corner. Only the selected stretch is graded. The rest keeps its current grade.";
const noReceivingSpace = "No fitted waste destination can receive this slope's cut.";
const subsectionsOverlap = (a: EdgeSection, b: EdgeSection) => a[0] < b[1] && b[0] < a[1];
const missingHybridProfile = "Hybrid needs equal lengths on both sides of the crest. This slope could not connect the inside cut to fill beyond the landfill boundary. Try a gentler slope.";

function ChoiceHeading({ title, value, open, onToggle, disabled, subgroup, headingRef, help }: {
    title: string; value?: string; open: boolean; onToggle: () => void; disabled?: boolean; subgroup?: boolean;
    headingRef?: React.Ref<HTMLHeadingElement>; help?: string;
}) {
    const Heading = subgroup ? "h5" : "h4";
    return <Heading ref={headingRef} className={help ? styles.choiceHeadingWithInfo : undefined}>
        <ActionButton className={styles.choiceGroupToggle} expanded={open} disabled={disabled}
            tooltip={`Show or hide ${title.toLowerCase()} choices for this edge.`} onClick={onToggle}>
            <span>{value ? `${title} · ${value}` : title}</span>
            <span>{open ? "Hide" : "Show"}</span>
        </ActionButton>
        {help && <FailureInfo reason={help} label={`About ${title.toLowerCase()}`} />}
    </Heading>;
}

function PlanView({ landmark, slopeIcon, outline, edges, zones, selected, bounds, receivers, recordedReceiver, selectEdge, constraints, blockedPath,
    conflictPath, finish = [], gaps = [], after = false, caption }: {
    landmark?:MapPoint; slopeIcon?:number;
    outline: MapPoint[]; edges: Edge[]; zones: Zone[]; selected: Edge;
    bounds: ReturnType<typeof getBounds>; receivers: ReturnType<typeof draftScreen>["receivers"];
    recordedReceiver?: MapPoint; selectEdge?: (edge: number) => void; after?: boolean; caption?: string;
    constraints?: readonly string[]; blockedPath: string; conflictPath?: string;
    finish?: readonly CornerFinish[];
    gaps?: readonly { edge: number; range: EdgeSection; fence: readonly MapPoint[] }[];
}) {
    const id = useId().replace(/:/g, "");
    const heading = caption ?? (after ? "Proposed grade" : "Surveyed site");
    const bends=curveRuns(edges);
    const highlighted=(i:number)=>i===selected.index || (bends.has(i)&&bends.get(i)===bends.get(selected.index));
    const span = Math.max(bounds.maxX - bounds.minX, bounds.maxZ - bounds.minZ);
    const pad = Math.max(constraints || finish.some(join => join.surface.length) ? 52 : 8, span * 0.045), dot = Math.max(2, span * 0.009);
    const x = bounds.minX - pad, y = -bounds.maxZ - pad;
    const width = bounds.maxX - bounds.minX + 2 * pad, height = bounds.maxZ - bounds.minZ + 2 * pad;
    return <figure className={styles.plan}>
        <figcaption>{heading}</figcaption>
        <svg viewBox={`0 0 ${width} ${height}`} preserveAspectRatio="xMidYMid meet"
            role="img" aria-label={`${heading}, edge ${selected.index + 1} highlighted`}>
            <defs>
                <clipPath id={`${id}-inside`}><polygon points={points(outline)} /></clipPath>
                <clipPath id={`${id}-outside`}><path clipRule="evenodd" fillRule="evenodd"
                    d={`M${x},${y} H${x + width} V${y + height} H${x} Z ${polygonPath(outline)}`} /></clipPath>
            </defs>
            <g transform={`translate(${-x} ${-y})`}>
            <polygon points={points(outline)} className={styles.lot} />
            {constraints?.map((path, kind) => path && <path key={kind} d={path} fill={platLayers[kind].color}
                stroke={platLayers[kind].color} strokeWidth={dot * 0.22} className={styles.constraint} />)}
            {after && blockedPath && <path d={blockedPath} fill="none" stroke="#ff8280" strokeWidth={dot * 0.45} />}
            {after && zones.filter(zone => zone.side > 0 || !finish.some(join => join.edgeShoulder && join.node === zone.edge.index))
                .map(zone => <polygon key={`${zone.edge.index}-${zone.edge.center.join(",")}-${zone.treatment}`} points={points(zone.points)} data-treatment={zone.treatment}
                data-dirt={zone.dirt || undefined}
                className={styles.zone} clipPath={`url(#${id}-${zone.side > 0 ? "inside" : "outside"})`} />)}
            {after && finish.filter(join => join.fence.length >= 2).map(join => <g key={join.node}>
                {join.surface.length > 2 && <polygon points={points(join.surface)} data-treatment="outward" data-dirt={join.material === "dirt" || undefined}
                    className={styles.zone} clipPath={`url(#${id}-outside)`} />}
                <polyline points={points(join.fence)} fill="none" stroke="#e4e4d2" strokeWidth={dot * .45}
                    strokeDasharray={`${dot} ${dot * .6}`} />
                <title>{join.edgeShoulder ? `Edge ${join.node + 1} · Measured shoulder and replacement fence` :
                    join.status === "as-is" ? `Corner ${join.node + 1} · Fence via original node` :
                    `Corner ${join.node + 1} · ${join.status === "shortened" ? "Shortened" : "Full"} transition · ${join.material === "dirt" ? "Dirt" : "Landfill"} surface and proposed fence`}</title>
            </g>)}
            {after && Array.from(shoulderJoins(finish, outline), ([node, { point }]) =>
                <g key={`join-${node}`} transform={`translate(${point[0]} ${-point[1]})`}>
                    <circle r={dot * 3.1} fill="#213238" stroke="#ffda8a" strokeWidth={dot * .45} />
                    <text y={dot * 1.35} textAnchor="middle" fill="#ffda8a" fontSize={dot * 3.6}>C{node + 1}</text>
                    <title>{`Corner ${node + 1} · Shared shoulder and continuous fence`}</title>
                </g>)}
            {after && gaps.filter(gap => gap.fence.length > 0).map(gap =>
                <polyline key={`${gap.edge}:${gap.range[0]}`} points={points(gap.fence)} fill="none" stroke="#e4e4d2"
                    strokeWidth={dot * .45} strokeDasharray={`${dot} ${dot * .6}`}>
                    <title>{`Edge ${gap.edge + 1} · Fence around the unchanged subsection`}</title>
                </polyline>)}
            {after && zones.filter(zone => zone.treatment === "outward" && gaps.some(gap => gap.edge === zone.edge.index))
                .map(zone => <polyline key={`shoulder-fence:${zone.edge.index}:${zone.edge.center.join(",")}`}
                    points={points([zone.points[3], zone.points[2]])} fill="none" stroke="#e4e4d2"
                    strokeWidth={dot * .45} strokeDasharray={`${dot} ${dot * .6}`} />)}
            {after && receivers.map(({ point, radius }) => <circle key={point.join(",")} cx={point[0]} cy={-point[1]} r={radius ?? receiverRadius}
                className={styles.receiverArea} clipPath={`url(#${id}-inside)`} />)}
            {recordedReceiver && <circle cx={recordedReceiver[0]} cy={-recordedReceiver[1]} r={dot * 0.8} className={styles.recorded} />}
            {after && zones.flatMap(zone => {
                if (zone.dirt) return [];
                const targets = zone.mounds?.map(mound => mound.point) ?? (zone.destination ? [zone.destination] : []);
                const [sx, sz] = zone.edge.center;
                return targets.map(([dx, dz], index) => <g key={`${zone.edge.index}-${zone.edge.center.join(",")}-${zone.treatment}-${index}`}
                    className={zone.edge.index === selected.index ? styles.activeRoute : styles.route}>
                    <line x1={sx} y1={-sz} x2={dx} y2={-dz} className={styles.transfer}
                        strokeWidth={dot * (zone.edge.index === selected.index ? 0.85 : 0.5)} strokeDasharray={`${dot * 2} ${dot}`} />
                        <polygon points={routeArrow(zone.edge.center, [dx, dz], dot)} className={styles.arrowHead} />
                    <circle cx={sx} cy={-sz} r={dot * 0.75} className={styles.cutPoint} />
                    <circle cx={dx} cy={-dz} r={dot * 0.55} className={styles.receivePoint} />
                </g>);
            })}
            {edges.map(edge => <line key={edge.index} x1={edge.start[0]} y1={-edge.start[1]} x2={edge.end[0]} y2={-edge.end[1]}
                strokeWidth={dot * (highlighted(edge.index) ? 1.5 : 0.45)}
                className={highlighted(edge.index) ? styles.selectedEdge : styles.edge} />)}
            {after && conflictPath && <path data-conflict-highlight d={conflictPath} className={styles.conflictHighlight} strokeWidth={dot * .55} />}
            {landmark && <g transform={`translate(${landmark[0]} ${-landmark[1]}) scale(${dot})`}>
              <title>Main building</title><path d="M-3 2V-1L0 -3L3 -1V2H1V0H-1V2Z" fill="#fff" stroke="#382b24" strokeWidth=".45"/>
            </g>}
            {slopeIcon!==undefined && <g transform={`translate(${selected.center[0]} ${-selected.center[1]})`}>
                <circle r={dot*2.8} fill="#2a251e" stroke="#ffcf70" strokeWidth={dot*.35}/>
                <text y={dot*1.2} textAnchor="middle" fontSize={dot*3.4} fill="white">{selected.index+1}</text>
            </g>}
            {!!slopeIcon && <g transform={`translate(${selected.center[0]} ${-selected.center[1]-dot*6}) scale(${dot})`}>
              <rect x="-8" y="-3" width="16" height="5" fill="#28211c"/><path d="M-7 1V-2L-2 1Z" fill="#ffd06b"/>
              <text x="-1" y="1" fontSize="3.6" fill="white">1:{slopeIcon}</text>
            </g>}
            {selectEdge && edges.map(edge => <line key={edge.index} x1={edge.start[0]} y1={-edge.start[1]} x2={edge.end[0]} y2={-edge.end[1]}
                strokeWidth={dot * 5} className={styles.hitEdge} onClick={() => selectEdge(edge.index)}><title>{bends.has(edge.index) ? `Edges ${bends.get(edge.index)!.first+1}–${bends.get(edge.index)!.last+1}` : `Edge ${edge.index + 1}`}</title></line>)}
            </g>
        </svg>
    </figure>;
}

function clearShoulderSections(edge:Edge,grade:EdgeChoice,survey:DraftSurvey,features:readonly PlatFeature[]) {
    const count=sectionCount(edge);
    const blockers=platBlockers(edge,grade,survey.cells,features,survey.profiles);
    const clear:EdgeSection[]=blockers.length
        ?platClearSections(edge,grade,survey.cells,blockers,features,undefined,survey.profiles)
        :[[0,count]];
    return clear.filter(([start,end])=>(end-start)*edge.length/count>=16);
}

// Only stations cleared by the normal Outward screen can reach the closed-cap soil solver.
export function lateOutwardSections(survey:DraftSurvey,features:readonly PlatFeature[],saved:string,index:number) {
    const outline=survey.outline.map(mapPoint),edges=getEdges(outline),edge=edges[index];
    const choices=decodeChoices(saved.split("~")[0].split(":")[1]||"",outline.length);
    const spans:Record<number,EdgeSection[]>={};
    if(!edge||edges.length!==outline.length||!survey.profiles)return spans;
    const existing=choices[index];
    if(existing&&existing.treatment!=="keep"&&existing.treatment!=="outward")return spans;
    const count=sectionCount(edge);
    for(const ratio of ratios){
        if(ratio<2||ratio>10||ratio<=(existing?.ratio&&existing.treatment==="outward"?existing.ratio:0))continue;
        const grade:EdgeChoice={treatment:"outward",ratio,receiver:"near",width:16};
        const {low,high}=shoulderBounds(edges,choices,edge,grade,survey.profiles);
        for(const [a,b] of clearShoulderSections(edge,grade,survey,features)){
            const section:EdgeSection=[Math.max(a,low),Math.min(b,high)];
            if((section[1]-section[0])*edge.length/count<16)continue;
            const part={...grade,section};
            if(!edgeGradeRuns(edge,part,survey.profiles)||platBlockers(edge,part,survey.cells,features,survey.profiles).length)continue;
            const zones=getZones([edge],{[index]:part},survey.cells,survey.profiles);
            if(slopeOutsideSurvey(outline,zones,survey.profiles.terrain?.[3]?.surveyRun))continue;
            const minimums=calculatePreviewMinimums(outline,edges,{...choices,[index]:part},survey.profiles,undefined,undefined,index);
            if(minimums.checks[index].some(distanceCheckFails))continue;
            (spans[ratio]??=[]).push(section);
        }
    }
    return spans;
}

export function LateBankVisual({survey,features,surveyedBounds,index,ratio,onPick,sections}:{
    sections?:EdgeSection[];
    survey:DraftSurvey; features?:readonly PlatFeature[]; surveyedBounds?:SurveyBounds; index:number;ratio:number;onPick:(i:number)=>void
}) {
    const [detail,show]=useState(false);
    const outline=survey.outline.map(mapPoint),edges=getEdges(outline),selected=edges.find(b=>b.index===index);
    if(!selected)return <p>No editable banks.</p>;
    const choice:EdgeChoice=ratio?{...defaultChoice,treatment:"outward",ratio,section:sections?.[0]}:defaultChoice;
    const building=features?.find(f=>f.kind===13);
    const zones=(sections??[]).flatMap(section=>getZones(edges,{[index]:{...choice,section}},survey.cells,survey.profiles));
    return <div data-landfill-scroll="" style={{width:"600px",height:"445px",overflowY:"auto"}}>
        <ActionButton disabled={!features} onClick={()=>show(true)}>Detailed obstacle map</ActionButton>
        {detail&&features&&createPortal(<div className={styles.overlay} style={{zIndex:100}} onMouseDown={e=>e.stopPropagation()}>
            <section className={styles.dialog+" "+styles.lateMap} role="dialog" aria-modal="true" style={{width:"980px"}}>
            <header className={styles.header}><h2 style={{whiteSpace:"nowrap"}}>{"Edge "+(index+1)+" - "+(ratio?"Outward 1:"+ratio:"Existing slope")}</h2><ActionButton onClick={()=>show(false)}>Close map</ActionButton></header>
            <div data-landfill-scroll="" style={{overflowY:"auto",padding:"10px"}}>
            <ObstacleMap features={features} surveyedBounds={surveyedBounds} terrainStep={survey.profiles?.terrain?.[3]?.step} outline={outline} edge={selected} zones={zones}/>
            <EdgeSection edge={selected} choice={choice} samples={survey.profiles}/>
            <p>{ratio?"Survey preview. Check the edge to confirm the fill and fence movement.":"Select an available slope in the editor to preview proposed fill."}</p>
            </div></section></div>,document.querySelector("[data-landfill-overlay]")??document.body)}
        <>
        <div className={styles.mapPair}><PlanView outline={outline} edges={edges} selected={selected} bounds={getBounds(outline)}
            landmark={building?[(building.minX+building.maxX)/2,(building.minZ+building.maxZ)/2]:undefined} slopeIcon={ratio}
            constraints={features&&platPaths(features)} zones={zones} after receivers={[]} blockedPath="" caption={"Closed site - Edge "+(index+1)} selectEdge={onPick}/></div>
        {ratio>0&&<EdgeSection edge={selected} choice={choice} samples={survey.profiles}/>}
        </>
        <p>Check the edge to verify the slope, soil and fence position.</p>
    </div>;
}

export function SavedGradingSchematic({ survey, saved, fallback, features, finish, caption = "Saved grading draft" }: {
    survey: DraftSurvey; saved: string; fallback: React.ReactNode; features?: readonly PlatFeature[]; finish?: readonly CornerFinish[];
    caption?: string;
}) {
    const outline = useMemo(() => survey.outline.map(mapPoint), [survey.outline]);
    const edges = useMemo(() => getEdges(outline), [outline]);
    const choices = useMemo(() => decodeChoices(saved.split(":")[1], outline.length), [saved, outline.length]);
    const base = useMemo(() => getZones(edges, choices, survey.cells, survey.profiles), [edges, choices, survey.cells, survey.profiles]);
    const recordedMounds = useMemo(() => readMoundLayout(saved), [saved]);
    useEffect(()=>{trigger("landfillLifecycle","gradeTrace","diagram mounted edges="+edges.length+" finish="+(finish?.length??0));},[saved]);
    const recorded = Object.keys(recordedMounds).length > 0;
    const placementsJob = usePreviewJob(() => sampleDraftMounds(outline, edges, choices, base, survey.profiles, features),
        [outline, edges, choices, base, survey.profiles, features], !recorded && Object.values(choices).some(grade => !!grade.inwardLayout));
    const placements = recorded ? recordedMounds : placementsJob.value;
    const additional = readAdditionalSubsections(saved);
    const zones = [...getZones(edges, choices, survey.cells, survey.profiles, placements),
        ...additional.flatMap(({ edge, grade, mounds }) => edges[edge] ?
            getZones([edges[edge]], { [edge]: grade }, survey.cells, survey.profiles, { [edge]: mounds }) : [])];
    const finishes = finish?.filter(join => {
        const incoming = edges[(join.node + edges.length - 1) % edges.length], outgoing = edges[join.node];
        if (!incoming || !outgoing || join.fence.length < 2) return false;
        if (join.edgeShoulder) return choices[outgoing.index]?.treatment === (join.material === "dirt" ? "outward" : "hybrid");
        return describeCornerPair(cornerTreatment(incoming, choices[incoming.index], true),
            cornerTreatment(outgoing, choices[outgoing.index], false)).exteriorMaterial === join.material;
    });
    if (!zones.length) return <>{fallback}</>;
    const recordedReceiver = survey.completedReceiver && mapPoint(survey.completedReceiver);
    const receivers = zones.flatMap(zone => zone.mounds ? zone.mounds.map(mound => ({ ...mound, edges: 1 })) :
        zone.receiver ? [{ point: zone.receiver, edges: 1 }] : []);
    const bounds = getBounds(outline.concat(zones.flatMap(zone => zone.destination ? [...zone.points, zone.destination] : zone.points),
        recordedReceiver ? [recordedReceiver] : [], finishes?.flatMap(join => [...join.surface, ...join.fence]) ?? []));
    return <div className={styles.savedSchematic}>
        <PreviewJobStatus label="Checking recorded waste destinations" job={placementsJob} />
        <PlanView caption={caption} after outline={outline} edges={edges} zones={zones} selected={zones[0].edge}
            bounds={bounds} receivers={receivers} recordedReceiver={recordedReceiver} blockedPath="" finish={finishes} />
        <ul className={styles.legend}>
            {zones.some(zone => zone.side > 0) && <li data-key="cut">Inside work</li>}
            {zones.some(zone => zone.side < 0) && <li data-key="fill">Outside work</li>}
            {(finishes?.some(join => join.material === "dirt" && join.surface.length >= 3) || Object.values(choices).some(choice => choice?.treatment === "outward")) &&
                <li data-key="dirt">Dirt surface</li>}
            {!!finishes?.length && <li data-key="existing">Proposed fence</li>}
            <li data-key="proposed">Waste route</li>
        </ul>
    </div>;
}

const existingProfile = "18,44 88,44 121,58 157,121 228,125 302,130";
const profiles: Record<Treatment, { grade: string; cap: string }> = {
    keep: { grade: existingProfile, cap: "18,40 88,40 121,54 157,117" },
    wall: { grade: "18,44 88,44 121,48 157,48 157,121 228,125 302,130", cap: "18,40 88,40 121,44 157,44" },
    outward: { grade: "18,44 88,44 121,58 157,77 215,112 263,127 302,130", cap: "18,40 88,40 121,54 157,73 215,108 263,123" },
    inward: { grade: "18,44 49,44 82,66 121,100 157,121 228,125 302,130", cap: "18,40 49,40 82,62 121,96 157,117" },
    hybrid: { grade: "18,44 65,44 111,62 157,92 202,113 244,126 302,130", cap: "18,40 65,40 111,58 157,88 202,109 244,122" },
};

function EdgeSection({ edge, choice, samples }: { edge: Edge; choice: EdgeChoice; samples?: GradingProfiles }) {
    const measured = surveyedCrossSection(edge, choice, samples);
    if (measured && choice.treatment !== "keep") {
        const { crest, rim, toe } = measured;
        const runs = edgeGradeRuns(edge, choice, samples);
        const outward = runs?.outward;
        const innerRun = outward?.inset ?? runs?.innerRun ?? 0;
        const outerRun = runs?.outerRun ?? 0;
        const ratio = choice.ratio ?? 1;
        const fitted = measuredHybrid(edge, choice, samples);
        const from = (choice.section?.[0] ?? 0) * edge.length / sectionCount(edge);
        const to = (choice.section?.[1] ?? sectionCount(edge)) * edge.length / sectionCount(edge);
        const hybrid = fitted?.complete ? fitted.at((from + to) / 2) : undefined;
        // The profile grid and older three-point survey may use different height datums.
        const raw = samples?.terrain?.[2][edge.index];
        const original = choice.treatment==="inward" && raw?.length
            ? outwardCrest(raw,from,to,ratio,samples?.terrain?.[3]?.surveyRun ?? 48) : undefined;
        const rimSample = original?.section.find(([d]) => d === 0);
        const edgeHeight = hybrid ? hybrid.elevation : outward?.rimHeight ?? rimSample?.[1] ?? rim;
        const crestX = -(hybrid?.crest ?? outward?.inset ?? original?.inset ?? 0);
        const center = hybrid ? -hybrid.crest : 0;
        const endHeight = edgeHeight - (hybrid?.reach ?? outerRun) / ratio;
        const startHeight = edgeHeight + (hybrid?.reach ?? innerRun) / ratio;
        const width = Math.max(24, innerRun, outerRun, -crestX+8);
        const left = hybrid ? center - hybrid.reach - 8 : outward ? -innerRun - 10 : -width;
        const right = hybrid ? center + hybrid.reach + 8 : outward ? outerRun + 8 : width;
        const ground = (hybrid ? fitted?.section : (outward ?? original)?.section)?.filter(([d]) => d >= left && d <= right);
        const heights = ground?.length ? ground.map(p => p[1]) : [crest, rim, toe];
        const minHeight = Math.min(...heights, endHeight);
        const maxHeight = Math.max(...heights, startHeight);
        const x = (distance: number) => 30 + (distance - left) * 260 / (right - left);
        const y = (height: number) => 115 - (height - minHeight) * 81 / Math.max(1, maxHeight - minHeight);
        const point = (distance: number, height: number) => `${x(distance)},${y(height)}`;
        const existing = ground?.length ? ground.map(([d,h]) => point(d,h)).join(" ")
            : [point(-24, crest), point(0, rim), point(24, toe)].join(" ");
        const proposed = [point(hybrid ? center - hybrid.reach : -innerRun, startHeight), point(center, edgeHeight),
            point(hybrid ? center + hybrid.reach : outerRun, endHeight)].join(" ");
        const slope = (from: number, to: number) => {
            const grade = Number(((from - to) * 100 / 24).toFixed(1));
            return grade === 0 ? "0%" : `${Math.abs(grade)}% ${grade > 0 ? "down" : "up"}`;
        };
        return <figure className={styles.section}>
            <figcaption><span>{`Edge ${edge.index + 1} cross-section`}</span>
                <span>{runs ? `Target ${gradeLabel(ratio)}` : "Surveyed grade"}</span></figcaption>
            <svg viewBox="0 0 320 156" role="img" aria-label={`Existing and target grades across edge ${edge.index + 1}, from inside toward outside`}>
                <polygon points={`${existing} ${x(ground?.[ground.length - 1]?.[0] ?? 24)},128 ${x(ground?.[0]?.[0] ?? -24)},128`} className={styles.existingGround} />
                <line x1={x(0)} y1="19" x2={x(0)} y2="128" className={styles.rimLine} />
                {(hybrid || outward || original) && <line x1={x(crestX)} y1="24" x2={x(crestX)} y2="128" className={styles.rimLine} />}
                {runs && <polyline points={proposed} className={styles.proposedLine} />}
                <polyline points={existing} className={styles.beforeLine} />
                {hybrid || outward || original ? <text x={x(crestX)} y="17" textAnchor="middle">Crest</text> : <text x="160" y="17" textAnchor="middle">Original edge</text>}
                {!outward && !original && <text x="30" y="17">Inside</text>}
                <text x="290" y="17" textAnchor="end">Outside</text>
                {hybrid || outward || original ? <text x={x(0)} y="144" textAnchor="middle">Boundary</text> : <>
                    <text x={x(-24)} y="144" textAnchor="middle">24 m in</text>
                    <text x={x(24)} y="144" textAnchor="middle">24 m out</text>
                </>}
            </svg>
            <ul className={`${styles.legend} ${styles.sectionLegend}`}>
                <li><span className={styles.existingSwatch} />{hybrid || outward ? "Surveyed ground across the middle of this section" : `Existing grade from inside to outside (${slope(crest, rim)} inside, ${slope(rim, toe)} outside)`}</li>
                {outward && runs && <li>{outward.reach ? describeSlopeRun(runs) : "No measured toe at this slope. The reach is an estimate."}</li>}
                {choice.treatment === "outward" && !outward && <li>Crest unavailable here. Boundary estimate only.</li>}
                {runs && <li><span className={styles.targetSwatch} />{`Draft grade (${gradeLabel(ratio)})`}</li>}
                {hybrid && <li>{`Surveyed crest ${distanceLabel(hybrid.crest)} inside the original edge · ${distanceLabel(hybrid.reach)} on each side`}</li>}
            </ul>
        </figure>;
    }
    const { grade, cap } = profiles[choice.treatment];
    return <figure className={styles.section}>
        <figcaption><span>{`Edge ${edge.index + 1} cross-section`}</span><span>{choice.ratio ? `${gradeLabel(choice.ratio)} · schematic` : "Schematic"}</span></figcaption>
        <svg viewBox="0 0 320 156" role="img" aria-label={`Schematic existing and proposed profiles for edge ${edge.index + 1}`}>
            <path d="M18 145 H302 V130 L228 125 L157 121 L121 58 L88 44 H18 Z" className={styles.existingGround} />
            {choice.treatment === "inward" && <polygon points="49,44 88,44 121,58 157,121 121,100 82,66" className={styles.cutArea} />}
            {choice.treatment === "outward" && <polygon points="121,58 157,77 215,112 263,127 228,125 157,121" className={styles.fillArea} />}
            {choice.treatment === "hybrid" && <>
                <polygon points="65,44 88,44 121,58 137,86 111,62" className={styles.cutArea} />
                <polygon points="137,86 157,92 202,113 244,126 228,125 157,121" className={styles.fillArea} />
            </>}
            {choice.treatment === "wall" && <line x1="157" y1="48" x2="157" y2="125" className={styles.wallLine} />}
            <line x1="157" y1="19" x2="157" y2="145" className={styles.rimLine} />
            <polyline points={grade} className={styles.proposedLine} />
            <polyline points={existingProfile} className={styles.beforeLine} />
            <polyline points={cap} className={styles.capLine} />
            <text x="18" y="24">Inside</text><text x="157" y="14" textAnchor="middle">Original edge</text><text x="249" y="24">Outside</text>
        </svg>
        <ul className={`${styles.legend} ${styles.sectionLegend}`}>
            <li><span className={styles.existingSwatch} />Existing grade</li>
            <li><span className={styles.targetSwatch} />Draft grade</li>
            <li><span className={styles.capSwatch} />Future clean cap</li>
        </ul>
    </figure>;
}

function AfterUse({ screen, zones, hasRecordedReceiver }: {
    screen: ReturnType<typeof draftScreen>; zones: Zone[]; hasRecordedReceiver: boolean;
}) {
    const outward = zones.filter(zone => zone.treatment === "outward").length;
    return <section className={styles.afterUse} aria-label="Later site uses">
        <h3>Later site uses</h3>
        <div className={styles.screenArea}>
            <strong>{screen.outsideReview === undefined ? "—" : `${(100 * screen.outsideReview).toFixed(1)}%`}</strong>
            <span>{screen.outsideReview === undefined ? "Survey grid too coarse for an area estimate" :
                "of the site outside proposed work zones"}</span>
        </div>
        {(screen.overlaps || screen.sharedReceivers > 0) && <p className={styles.warning}>
            {screen.sharedReceivers > 0 ? "Several edges send waste to the same area. Their combined volume must fit." :
                "Some work zones overlap. The final check considers these edges together."}
        </p>}
        {outward > 0 && <p className={styles.warning}>The cap must also cover the outward slopes.</p>}
        <h4>Solar</h4>
        <p>A level area designed into the plan can qualify. Check access, cap depth and settlement.</p>
        <h4>Meadow</h4>
        <p>Sloped ground may work with a suitable cap, drainage and safe access.</p>
        {hasRecordedReceiver && <p className={styles.muted}>The completed plan’s receiving cell stays on the map while you compare drafts.</p>}
    </section>;
}

const soilPreviewBinding = bindValue<string>("landfillLifecycle", "gradingSoilPreview", "");
let nextSoilRequest = 0;
export function LandfillGradingDraft({ previewSite, survey, saved, save, cancel, features, surveyedBounds, frontageEdges, surveyProgress, conductSurvey, surveyFeedback,
    saveStatus, saveFeedback, readOnlyPreview = false, physicalPreview = false, editorEarthwork = false, automaticDefault = false,
    extendedSearch = false, onSearchLimit, reportDefault, reportDefaultStatus, startRecommendation, reviewFarm, lateOutward = false,
    conversion, conversionArea }: {
    previewSite?: string; survey: DraftSurvey; saved: string; save: (request: string) => number; cancel: () => void;
    features?: readonly PlatFeature[]; surveyedBounds?: SurveyBounds; frontageEdges?: readonly number[]; surveyProgress: number;
    conductSurvey: () => void; surveyFeedback: string; saveStatus: string; saveFeedback: string;
    readOnlyPreview?: boolean; physicalPreview?: boolean; editorEarthwork?: boolean; automaticDefault?: boolean;
    extendedSearch?: boolean;
    onSearchLimit?: () => void;
    reportDefault?: (message: string, ready?: boolean) => void;
    reportDefaultStatus?: (status: { ruledOut: number; error: string; retry: (() => void) | undefined; saving: boolean; lastRejected: string }) => void;
    startRecommendation?: () => void;
    reviewFarm?: (id: string) => void;
    lateOutward?: boolean;
    conversion?: Workflow; conversionArea: number;
}) {
    const dialog = useRef<HTMLElement>(null);
    const slopeHeading = useRef<HTMLHeadingElement>(null);
    const tooltip = useTooltip();
    const outline = useMemo(() => survey.outline.map(mapPoint), [survey.outline]);
    const edges = useMemo(() => getEdges(outline), [outline]);
    const curves = useMemo(()=>curveRuns(edges),[edges]);
    const [signature, values] = saved.split(":");
    const baseline = useMemo(() => decodeChoices(values, outline.length), [values, outline.length]);
    const editableEdge=(i:number)=>!lateOutward || (!curves.has(i) &&
        ["keep","outward"].includes(baseline[i]?.treatment ?? "keep") &&
        !readAdditionalSubsections(saved).some(s=>s.edge===i && s.grade.treatment!=="outward"));
    const picker = edges.filter(e=>!curves.has(e.index)||curves.get(e.index)?.first===e.index);
    const [edgeIndex, setEdgeIndex] = useState(() => picker.find(e=>editableEdge(e.index))?.index ?? 0);
    const arc = curves.get(edgeIndex);
    const [choices, setChoices] = useState(() => baseline);
    const storedSubsections = useMemo(() => readAdditionalSubsections(saved), [saved]);
    const [subsections, setSubsections] = useState<SubsectionDraft[]>(() =>
        storedSubsections.map(({ edge, grade }, index) => ({ edge, grade, id: index + 1 })));
    const [activeSubsectionId, setActiveSubsectionId] = useState<number>();
    const [shoulderPicker, setShoulderPicker] = useState<"start" | "end">();
    const [fittingShoulder, setFittingShoulder] = useState(false);
    const shoulderFitRun = useRef(0);
    const nextSubsectionId = useRef(storedSubsections.length);
    const [reviewedSubsections, setReviewedSubsections] = useState<ReadonlySet<string>>(() =>
        new Set(storedSubsections.flatMap(({ edge }, index) => [`${edge}:0`, `${edge}:${index + 1}`])));
    const [approvalAttempted, setApprovalAttempted] = useState(false);
    const [openSection, setOpenSection] = useState<string>();
    const [moundRequest, setMoundRequest] = useState(0);
    const relocation = useRef<HTMLElement>(null);
    const [choiceMade, setChoiceMade] = useState(false);
    const [collapsedGroups, setCollapsedGroups] = useState<ReadonlySet<string>>(() => new Set());
    const [showReceivingDistances, setShowReceivingDistances] = useState(false);
    const [saveId, setSaveId] = useState(0);
    const [showSaving, setShowSaving] = useState(false);
    const [adjustment, setAdjustment] = useState("");
    const [fitFeedback, setFitFeedback] = useState("");
    const [fitFailed, setFitFailed] = useState(false);
    const [inspectKey, setInspectKey] = useState<string>();
    const [hideConstraints, setHideConstraints] = useState(false);
    const [selectedDefault, setSelectedDefault] = useState(false);
     const [rejectedDefaults, setRejectedDefaults] = useState<ReadonlyMap<string, DefaultGradePlan>>(() => new Map());
    const appliedRecommendation = useRef<string>();
    const [reducedPlan, setReducedPlan] = useState<DefaultGradePlan>();
    const autoRunning = useRef(false);
    const [lastRejected, setLastRejected] = useState("");
    const [view, setView] = useState<"grading" | "obstacles" | "conversion">("grading");
    const [ackId, ackProgress] = saveStatus.split(",").map(Number);
    const saveProgress = saveId && ackId === saveId ? ackProgress : saveId ? 5 : 0;
    const saving = saveProgress > 0 && saveProgress < 100;
    const approved = saveProgress === 100;
    const draft = encodeChoices(signature, choices, outline.length);
    const hasRatioPreview = Object.values(choices).some(edge => !!edge.ratio);
    const choicesChanged = draft !== encodeChoices(signature, baseline, outline.length);
    const subsectionsChanged = subsections.length !== storedSubsections.length ||
        subsections.some(({ grade, id }) => grade !== storedSubsections[id - 1]?.grade);
    const dirty = choicesChanged || subsectionsChanged ||
        edges.some(e=>!!choices[e.index]?.sharedCentral!==!!baseline[e.index]?.sharedCentral);
    const screening = useMemo<RecommendationScreen>(() => ({ clear: new Map(), surveyed: new Map(), work: new Map() }),
        [edges, survey.cells, survey.profiles, features, surveyedBounds]);
    const recommendationJob = usePreviewJob(function* () {
        if (reducedPlan) return reducedPlan;
        return features
            ? yield* recommendedGradePlan(survey, outline, edges, features, surveyedBounds, physicalPreview || editorEarthwork,
                frontageEdges, rejectedDefaults, screening, undefined, extendedSearch)
            : {};
    }, [edges, outline, survey.cells, features, survey.profiles, physicalPreview, editorEarthwork, surveyedBounds, frontageEdges, rejectedDefaults, screening, reducedPlan, extendedSearch], automaticDefault, extendedSearch ? 79000 : previewTimeoutMs);
    // A grouped curve stays as-is until the second pass. Native rejection
    // falls back to the straight plan without re-running a failed extension.
    const seedPlan = recommendationJob.value;
    const canExpand = automaticDefault && !!features && !!seedPlan && !rejectedDefaults.size &&
        !physicalPreview && !editorEarthwork &&
        edges.some(e=>(e.curve?.first===e.index || (extendedSearch && !e.curve)) && !seedPlan[e.index]);
    const expansion = usePreviewJob(function* () {
        return yield* recommendedGradePlan(survey, outline, edges, features!, surveyedBounds, false,
            frontageEdges, rejectedDefaults, screening, seedPlan, extendedSearch);
    }, [seedPlan, screening, rejectedDefaults, extendedSearch], canExpand, extendedSearch ? 79000 : previewTimeoutMs);
    useEffect(() => {
        if (automaticDefault && !extendedSearch &&
            (recommendationJob.error === previewTimeoutMessage || expansion.error === previewTimeoutMessage)) onSearchLimit?.();
    }, [automaticDefault, extendedSearch, recommendationJob.error, expansion.error]);
    const recommendation = canExpand && expansion.pending ? undefined : canExpand ? expansion.value ?? seedPlan : seedPlan;
    const originalRecommendation = recommendation ?? {};
    // Keep the measured mound candidates for a native capacity fallback.
    const recommended: DefaultGradePlan = {...originalRecommendation};
    if (automaticDefault && !physicalPreview && !editorEarthwork) {
        for(const [key,g] of Object.entries(originalRecommendation)){
            if(g.inwardLayout && (g.treatment==="hybrid" || g.treatment==="inward"))
                recommended[+key]={...g,inwardLayout:"uniform",sharedCentral:false,spacing:undefined};
        }
        if(rejectedDefaults.has(encodeChoices("",recommended,outline.length))) Object.assign(recommended,originalRecommendation);
    }
    const recommendedEdges = Object.entries(recommended).map(([index, grade]) => ({ index: +index, grade }));
    const selected = edges.find(edge => edge.index === edgeIndex) ?? edges[0];
    const facilityFrontage = !!frontageEdges?.includes(selected.index);
    const activeSubsection = subsections.find(entry => entry.id === activeSubsectionId && entry.edge === edgeIndex);
    const choice = activeSubsection?.grade ?? choices[edgeIndex] ?? defaultChoice;
    useEffect(() => {
        setFittingShoulder(false);
        return () => { shoulderFitRun.current++; };
    }, [edgeIndex, choice, choices, subsections, activeSubsectionId, survey.profiles, features, surveyProgress]);
    const changedEdges = Object.values(choices).filter(grade => grade.treatment !== "keep");
    const exteriorEdges = edges.filter(edge => choices[edge.index]?.treatment === "outward" || choices[edge.index]?.treatment === "hybrid");
    const independentShoulders = !physicalPreview && !editorEarthwork && subsections.length === 0 && exteriorEdges.length > 1 &&
        changedEdges.every(grade => grade.ratio && ["outward", "inward", "hybrid"].includes(grade.treatment));
    const boundsFor = (edge: Edge, grade: EdgeChoice) => survey.profiles
        ? shoulderBounds(edges, choices, edge, grade, survey.profiles)
        : { low: 0, high: sectionCount(edge), start: 0, end: 0 };
    const fitsEnds = (edge: Edge, grade: EdgeChoice) => {
        const {low, high} = boundsFor(edge, grade);
        return (grade.section?.[0] ?? 0) >= low && (grade.section?.[1] ?? sectionCount(edge)) <= high;
    };
    const needsIndependentTrim = independentShoulders ? exteriorEdges.find(edge => !fitsEnds(edge, choices[edge.index])) : undefined;
    const fittedIndependent = independentShoulders && !needsIndependentTrim;
    const canExtend = (fittedIndependent || shoulderClearsFixed()) && !automaticDefault && !readOnlyPreview && !!features &&
        changedEdges.every(g => g.treatment === "outward" || g.treatment === "hybrid");
    function shoulderClearsFixed() {
        return !physicalPreview && !editorEarthwork && !subsections.length && exteriorEdges.length === 1 &&
            !!choices[exteriorEdges[0].index].section;
    }
    const straightJob = usePreviewJob(function* () {
        return yield* fitStraightEnds(choices, survey, outline, edges, features!, surveyedBounds);
    }, [choices, outline, edges, features, survey.profiles, surveyedBounds], canExtend);
    const longer = straightJob.value && straightJob.value !== choices ? straightJob.value : undefined;
    const mixedShoulder = !physicalPreview && !editorEarthwork && subsections.length === 0 && exteriorEdges.length === 1 &&
        changedEdges.every(grade => grade.ratio && ["outward", "inward", "hybrid"].includes(grade.treatment))
        ? exteriorEdges[0] : undefined;
    const shoulderClearsNodes = !!mixedShoulder && fitsEnds(mixedShoulder, choices[mixedShoulder.index]);
    const interiorConstruction = !physicalPreview && !editorEarthwork && subsections.length === 0 &&
        changedEdges.length > 0 && changedEdges.every(grade => grade.treatment === "inward" && !!grade.ratio);
    const gradingMinimums = useMemo(() => calculatePreviewMinimums(outline, edges, { ...choices, [edgeIndex]: choice },
        survey.profiles, features, surveyedBounds), [outline, edges, choices, edgeIndex, choice, survey.profiles, features, surveyedBounds]);
    const cornerGround = survey.profiles?.terrain?.[3]?.cornerGround;
    const exteriorHeights = useMemo(() => {
        if (!Array.isArray(cornerGround) || cornerGround.length === 0 || cornerGround.length % 3 !== 0) return;
        const heights = new Map<string, number>();
        for (let i = 0; i < cornerGround.length; i += 3) {
            const [x, z, height] = cornerGround.slice(i, i + 3);
            if (Number.isInteger(x) && Number.isInteger(z) && Number.isFinite(height)) heights.set(`${x},${z}`, height);
        }
        return heights;
    }, [cornerGround]);
    const earthworkJob = usePreviewJob(function* () {
        if (subsections.length > 0) return {};
        const joins = gradingMinimums.exteriorTransitions;
        const exterior = exteriorHeights && joins.length > 0
            ? { joins, baselineHeight: (x: number, z: number) => exteriorHeights.get(`${x},${z}`) } : undefined;
        const result = yield* sampleGradingEarthwork(outline, edges, choices, survey.profiles, features, surveyedBounds,
            undefined, exterior, editorEarthwork || shoulderClearsNodes || fittedIndependent);
        if (result && features && (fittedIndependent || shoulderClearsNodes)) {
            for (const edge of exteriorEdges) {
                yield;
                const check = measuredFenceCheck(edge, result, survey.profiles, features);
                if ("fence" in check && check.fence && check.issue)
                    return { result, fenceIssue: `Edge ${edge.index + 1}. ${check.issue} Fit a shorter subsection or choose a steeper slope.` };
            }
        }
        return { result };
    }, [outline, edges, choices, survey.profiles, features, surveyedBounds, subsections.length, gradingMinimums.exteriorTransitions, exteriorHeights,
        editorEarthwork, shoulderClearsNodes, fittedIndependent]);
    const measuredEarthwork = earthworkJob.value;
    const earthwork = measuredEarthwork?.result;
    const finish = gradingMinimums.exteriorTransitions.flatMap(join => {
        const graded = earthwork?.exteriorFinishes.get(join.node);
        return graded ? [{ ...join, ...graded }] : join.material === "dirt" || join.status === "as-is" ? [join] : [];
    });
    const planWaste = earthwork ?? gradingMinimums.waste;
    const hasSharedExterior = gradingMinimums.exteriorTransitions.some(join =>
        join.material === "waste" || join.runs.every(run => run > 0));
    const wasteForInterior = hasSharedExterior && earthwork ? earthwork.wasteSurplus : planWaste?.surplus ?? 0;
    const mixedConstruction = editorEarthwork && Object.values(choices).some(grade =>
        grade.treatment === "outward" || grade.treatment === "hybrid");
    const donorEdges = edges.filter(edge => choices[edge.index]?.treatment === "inward");
    const slopeRuns = useMemo(() => new Map(ratios.map(ratio =>
        [ratio, selected && edgeGradeRuns(selected, { ...choice, ratio }, survey.profiles, "maximum")])),
    [selected, choice, survey.profiles]);
    const subsectionDrafts = useMemo(() => subsections.filter(entry => entry.edge === edgeIndex), [subsections, edgeIndex]);
    const primarySection = choices[edgeIndex]?.section;
    const takenSections = useMemo(() => {
        const other = subsectionDrafts.filter(entry => entry !== activeSubsection).flatMap(entry =>
            entry.grade.section ? [entry.grade.section] : []);
        if (activeSubsection && primarySection) other.push(primarySection);
        return other;
    }, [subsectionDrafts, activeSubsection, primarySection]);
    const groupKey = (group: ChoiceGroup) => activeSubsection ? `${edgeIndex}:${activeSubsection.id}:${group}` : `${edgeIndex}:${group}`;
    const groupOpen = (group: ChoiceGroup) => group === "section"
        ? openSection === groupKey(group) : !collapsedGroups.has(groupKey(group));
    const baseZones = useMemo(() => [
        ...getZones(edges, choices, survey.cells, survey.profiles),
        ...subsections.flatMap(({ edge, grade }) => getZones([edges[edge]], { [edge]: grade }, survey.cells, survey.profiles)),
    ], [edges, choices, subsections, survey.cells, survey.profiles]);
    const cornerSetback = physicalPreview && subsections.length > 0 ? 7 : 0;
    const measuredReceiving = useMemo(() => {
        const grid = survey.profiles?.terrain?.[3];
        if (!(interiorConstruction || shoulderClearsNodes || fittedIndependent) || !grid || !earthwork?.changes.length || earthwork.blockers.length) return;
        return measuredReceivingSpace(earthwork, grid, choices, features);
    }, [earthwork, survey.profiles, interiorConstruction, shoulderClearsNodes, fittedIndependent, choices, features]);
    const needsMounds = changedEdges.some(grade => !!grade.inwardLayout);
    const moundJob = usePreviewJob(() => sampleDraftMounds(outline, edges, choices, baseZones, survey.profiles, features,
        cornerSetback, measuredReceiving), [outline, edges, choices, baseZones, survey.profiles, features, cornerSetback, measuredReceiving], needsMounds);
    const placedMounds = moundJob.value;
    const savedMounds = useMemo(() => readMoundLayout(saved), [saved]);
    const displayedMounds = useMemo(() => {
        const retained = { ...placedMounds };
        for (const [edge, mounds] of Object.entries(savedMounds))
            if (!measuredReceiving && (!subsectionsChanged || subsections.length === 0) && choices[+edge] === baseline[+edge]) retained[+edge] = mounds;
        return retained;
    }, [placedMounds, savedMounds, choices, baseline, subsections.length, subsectionsChanged, measuredReceiving]);
    const subsectionMounds = useMemo(() => {
        const placements: Record<number, Mound[]> = {};
        if (!features || subsections.length === 0) return placements;
        const reserved = Object.values(displayedMounds).flat();
        for (const { id, edge, grade } of subsections) {
            if (!dirty && storedSubsections[id - 1]) {
                placements[id] = storedSubsections[id - 1].mounds;
                continue;
            }
            if (!grade.inwardLayout) continue;
            const balance = estimateEdgeBalance(edges[edge], grade, survey.profiles);
            if (!balance?.measured || balance.surplus < .5) continue;
            const fit = findMoundLayouts(outline, edges[edge], grade, balance.surplus, baseZones, features, reserved,
                cornerSetback, cornerSetback > 0).get(grade.inwardLayout);
            if (!fit) continue;
            placements[id] = fit;
            reserved.push(...fit);
        }
        return placements;
    }, [features, subsections, displayedMounds, edges, survey.profiles, outline, baseZones, dirty, storedSubsections, cornerSetback]);
    const missingMoundEdge = useMemo(() => edges.find(edge => {
        const grade = choices[edge.index];
        if (!grade?.ratio || grade.inwardLayout==="uniform" || (grade.treatment !== "inward" && grade.treatment !== "hybrid")) return false;
        const surplus = measuredReceiving?.volumes.get(edge.index) ?? estimateEdgeBalance(edge, grade, survey.profiles)?.surplus ?? 0;
        return (grade.treatment === "inward" || surplus >= .5) &&
            (!grade.inwardLayout || !displayedMounds[edge.index]?.length);
    }), [edges, choices, survey.profiles, displayedMounds, measuredReceiving]);
    const needsPlatSurvey = !features || !survey.profiles?.terrain;
    const moundReason = missingMoundEdge ? (needsPlatSurvey
        ? `Conduct a plat survey to find waste destinations for Edge ${missingMoundEdge.index + 1}.`
        : measuredReceiving ? `Edge ${missingMoundEdge.index + 1} needs a waste destination. See Waste relocation.`
        : `Choose a fitted mound layout for Edge ${missingMoundEdge.index + 1} before approving.`) : "";
    const sharedReceiver = useMemo(() => {
        if (!mixedConstruction || donorEdges.length !== 1 || !earthwork?.wasteSurplus || !features) return;
        const donor = donorEdges[0];
        return findMoundLayouts(outline, donor, choices[donor.index], earthwork.wasteSurplus * 1.05,
            baseZones, features, [], 7).get("central");
    }, [mixedConstruction, donorEdges[0], donorEdges.length, earthwork, features, outline, choices, baseZones]);
    const sharedConstructionIssue = mixedConstruction ? (
        donorEdges.length !== 1 ? "Choose one inward edge to supply the shoulders."
        : subsections.length ? "For this test, keep one grading section on each edge."
        : changedEdges.some(grade => !grade.ratio || grade.treatment === "wall") ? "Choose a slope ratio for every graded edge."
        : edges.some(edge => {
            const grade = choices[edge.index];
            return (grade?.treatment === "outward" || grade?.treatment === "hybrid") &&
                (!grade.section || grade.section[0] === 0 || grade.section[1] >= sectionCount(edge));
        }) ? "Move both ends of each shoulder away from the corners."
        : !earthwork ? "Conduct a plat survey to check the combined terrain plan."
        : earthwork.blockers.length ? `The selected grading footprint conflicts with ${earthwork.blockers[0]}.`
        : earthwork.cut < earthwork.wasteShoulder ? `The waste shoulders need ${Math.ceil(earthwork.wasteShoulder - earthwork.cut)} m³ more fill.`
        : !sharedReceiver?.length ? "The leftover waste needs room for a central mound."
        : "") : "";
    const physicalReason = mixedConstruction ? sharedConstructionIssue : physicalPreview && changedEdges.length > 0
        ? changedEdges.length > 1 ? "The physical preview builds one inward edge per plan."
        : changedEdges[0].treatment !== "inward" ?
            `${changedEdges[0].treatment === "outward" ? "Outward" : "Hybrid"} can be inspected here. Building it is disabled in this preview.`
        : !changedEdges[0].ratio ? "Choose an inward slope ratio."
        : "" : "";
    const zones = useMemo(() => [
        ...getZones(edges, choices, survey.cells, survey.profiles, displayedMounds),
        ...subsections.flatMap(({ id, edge, grade }) => getZones([edges[edge]], { [edge]: grade }, survey.cells, survey.profiles,
            { [edge]: subsectionMounds[id] })),
    ], [edges, choices, subsections, survey.cells, survey.profiles, displayedMounds, subsectionMounds]);
    const selectedMounds = activeSubsection ? subsectionMounds[activeSubsection.id] : displayedMounds[selected.index];
    const balance = estimateEdgeBalance(selected, choice, survey.profiles);
    const receiverVolume = measuredReceiving?.volumes.get(selected.index) ?? balance?.surplus;
    const receiverCornerSetback = choice.treatment === "inward" && !choice.section ? 7 : cornerSetback;
    type Alternative = { kept?: number; label: string; freed: number[]; mounds: Mound[]; volume: number };
    // Only run the extra spacing searches when comparing a conflict.
    function* compareFits(...args: Parameters<typeof sampleMoundLayouts>) {
        const rows = new Map<string, Mound[]>();
        for (const spacing of ["auto","spread","cluster"] as const) {
            args[2] = {...args[2],spacing};
            if (spacing !== "auto") args[11] = [2,3,4,5];
            const fits = yield* sampleMoundLayouts(...args);
            for (const [layout,points] of fits) {
                const label = typeof layout==="number" ? moundName(layout)+" ("+
                    (spacing==="auto"?"automatic":spacing==="spread"?"spread out":"clustered")+")" : moundName(layout);
                rows.set(label,points);
            }
        }
        return rows;
    }
    const comparisons = useMemo(() => new Map<string, Alternative[]>(), [selected.index, choices, survey, subsections]);
    const [comparison, showComparison] = useState<Alternative[]>();
    const [showOverlap, setShowOverlap] = useState(false);
    const [overlapScenario, setOverlapScenario] = useState(0);
    const [pickedOption, pickOption] = useState(0);
    const [openDirection,setOpenDirection]=useState(0);
    const rivals=Array.from(new Set((comparison??[]).flatMap(r=>r.freed)));
    const reverseFit=usePreviewJob(function*(){
        const rows: Alternative[]=[];
        if(!features) return rows;
        const grid=survey.profiles?.terrain?.[3];
        const clear=earthwork && grid ? measuredReceivingSpace({...earthwork,
            changes:earthwork.changes.filter(c=>c.edge!==selected.index)},grid,choices,features).terrainClear : undefined;
        for(const i of rivals){
            const grade=choices[i];
            if(!grade || subsections.some(s=>s.edge===i)) continue;
            const volume=measuredReceiving?.volumes.get(i) ?? estimateEdgeBalance(edges[i],grade,survey.profiles)?.surplus ?? 0;
            if(volume<.5) continue;
            const reserved=[...Object.entries(displayedMounds).filter(([k])=>+k!==i && +k!==selected.index).flatMap(([,m])=>m),
                ...subsections.filter(s=>s.edge!==selected.index).flatMap(s=>subsectionMounds[s.id]??[])];
            const layouts=yield* compareFits(outline,edges[i],grade,volume,baseZones.filter(z=>z.edge.index!==selected.index),
                features,reserved,grade.treatment==="inward"&&!grade.section?7:cornerSetback,false,undefined,clear);
            for(const [layout,mounds] of layouts) rows.push({label:layout,kept:i,freed:[selected.index],volume,mounds});
        }
        return rows;
    },[comparison,selected.index,choices,survey],!!comparison?.length);
    const forwardCount=comparison?.length??0;
    const previewOption=pickedOption<forwardCount?comparison?.[pickedOption]:reverseFit.value?.[pickedOption-forwardCount];
    const kept=previewOption?.kept??selected.index;
    const edgeNames=(ids:number[])=>ids.map(i=>"Edge "+(i+1)).join(" + ");
    const comparisonDialog = useRef<HTMLElement>(null);
    useLayoutEffect(() => {
        if (!comparison) return;
        setOpenDirection(0);
        const previous = document.activeElement as HTMLElement | null;
        comparisonDialog.current?.focus();
        return () => {
            if (previous && document.documentElement.contains(previous)) previous.focus();
        };
    }, [comparison]);
    const compareBounds = getBounds(outline);
    const compareButton = (reason?: string) => {
        const rows = reason && comparisons.get(reason);
        return rows && <ActionButton label="Compare relocation options" onClick={() => {pickOption(0); setShowOverlap(false); setOverlapScenario(0); showComparison(rows);}}>Compare relocation options</ActionButton>;
    };
    // Diagnostic only. Keep the required volume fixed and release reservations
    // one edge at a time. Never change the draft or approve a hypothetical fit.
    function* explainReceivingConflict(candidate: EdgeChoice, volume: number, zones: readonly Zone[],
        setback: number, measured = false): Generator<void, string> {
        const others = edges.map(e => e.index).filter(i => i !== selected.index &&
            (choices[i]?.treatment === "inward" || choices[i]?.treatment === "hybrid" ||
                !!displayedMounds[i]?.length || subsections.some(s => s.edge === i && subsectionMounds[s.id]?.length)));
        if (!others.length || !features) return "";
        const grid = survey.profiles?.terrain?.[3];
        const test = function* (free: number[]) {
            const reserved = [
                ...Object.entries(displayedMounds).filter(([i]) => !free.includes(+i) &&
                    (activeSubsection || +i !== selected.index)).flatMap(([, m]) => m),
                ...subsections.filter(s => s.id !== activeSubsectionId && !free.includes(s.edge))
                    .flatMap(s => subsectionMounds[s.id] ?? []),
            ];
            const clear = measured && earthwork && grid ? measuredReceivingSpace({ ...earthwork,
                changes: earthwork.changes.filter(c => !free.includes(c.edge)) }, grid, choices, features).terrainClear : undefined;
            return yield* compareFits(outline, selected, candidate, volume,
                zones.filter(z => !free.includes(z.edge.index)), features!, reserved, setback, false, undefined, clear);
        };
        const all = yield* test(others);
        if (!all.size) return "";
        const rows: Alternative[] = [];
        const add = (indices: number[], layouts: typeof all) => {
            for (const [layout, mounds] of layouts) rows.push({ label: layout + " / change " +
                indices.map(i => "Edge " + (i + 1)).join(" + "), freed: indices, mounds, volume });
        };
        const single: number[] = [];
        if (others.length === 1) single.push(others[0]);
        else for (const i of others) {
            const options = yield* test([i]);
            if (options.size) { single.push(i); add([i], options); }
        }
        if (!rows.length) add(others, all);
        const names = (single.length ? single : others).map(i => "Edge " + (i + 1)).join(single.length ? " or " : ", ");
        const reason = "Too much waste to relocate with the current plan. Edge " + (selected.index + 1) + " at 1:" + candidate.ratio + " needs " + Math.round(volume).toLocaleString() + " cubic m. " + (single.length ?
            "Space for this mound layout is reserved by another grade. Try changing " + names + "." :
            "Changing just one edge did not free enough space. Review the combined grades on " + names + ".");
        comparisons.set(reason, rows);
        return reason;
    }
    const receivingJob = usePreviewJob(function* () {
        const reserved = [
            ...Object.entries(displayedMounds).filter(([edge]) => activeSubsection || +edge !== selected.index).flatMap(([, mounds]) => mounds),
            ...Object.entries(subsectionMounds).filter(([id]) => +id !== activeSubsectionId).flatMap(([, mounds]) => mounds),
        ];
        if (!features || receiverVolume == null || receiverVolume < .5 || !(measuredReceiving || balance?.measured)) return undefined;
        const dimensions = showReceivingDistances ? new Map<InwardLayout, MoundSpace>() : undefined;
        const layouts = yield* sampleMoundLayouts(outline, selected, choice, receiverVolume, baseZones, features, reserved,
            receiverCornerSetback, !!activeSubsection && cornerSetback > 0, dimensions, measuredReceiving?.terrainClear);
        const counts = new Map<string,number[]>();
        const bySpacing = new Map<string,typeof layouts>();
        for (const spacing of ["auto","spread","cluster"] as const) {
            const fits = (choice.spacing??"auto")===spacing ? layouts : yield* sampleMoundLayouts(
                outline,selected,{...choice,spacing},receiverVolume,baseZones,features,reserved,
                receiverCornerSetback,false,undefined,measuredReceiving?.terrainClear,[2,3,4,5]);
            bySpacing.set(spacing,fits);
            counts.set(spacing,[2,3,4,5].filter(n=>fits.has(n as InwardLayout)));
        }
        const conflict = layouts.size || counts.get("auto")?.length ? "" : yield* explainReceivingConflict(choice, receiverVolume, baseZones,
            receiverCornerSetback, !!measuredReceiving);
        return { layouts, dimensions, conflict, counts, bySpacing };
    }, [displayedMounds, subsectionMounds, activeSubsection, activeSubsectionId, selected, choice, receiverVolume,
        balance?.measured, outline, baseZones, features, receiverCornerSetback, cornerSetback, showReceivingDistances, measuredReceiving], !automaticDefault);
    const receivingReview = receivingJob.value;
    // Browsing spacing should not invalidate the grade, scroll position or saved count.
    const [spacingExpanded,setSpacingExpanded]=useState(false);
    const [browseSpacing,setBrowseSpacing] = useState<EdgeChoice["spacing"]>();
    useEffect(()=>{setBrowseSpacing(undefined);setSpacingExpanded(false);},[selected.index, activeSubsectionId, choices]);
    const activeSpacing=browseSpacing ?? choice.spacing ?? "auto";
    const [mergeShape,setMergeShape]=useState<InwardLayout>();
    const [sharePrompt,setSharePrompt]=useState<InwardLayout>();
    const [combineEdge,setCombineEdge]=useState<number>();
    const [mergeReview,setMergeReview]=useState(false);
    const donors=edges.filter(e=>e.index!==selected.index &&
        choices[e.index]?.inwardLayout && choices[e.index].inwardLayout!=="crest" &&
        (measuredReceiving?.volumes.get(e.index) ?? 0)>=.5);
    const combinedSpacing=(shape:InwardLayout)=>typeof shape==="number"
        ? (sharePrompt===shape ? activeSpacing : undefined) ?? browseSpacing ?? donors.map(e=>choices[e.index]).find(c=>c.inwardLayout===shape)?.spacing ?? choice.spacing ?? "auto" : undefined;
    const combinedChoices=(shape:InwardLayout)=>{
        const next={...choices};
        for(const e of [...donors,selected]) next[e.index]={...next[e.index],inwardLayout:shape,spacing:combinedSpacing(shape),sharedCentral:true};
        return next;
    };
    const mergeJob=usePreviewJob(function*(){
        const fits=new Map<InwardLayout,Mound[]>();
        for(const shape of sharePrompt ? [sharePrompt] : ["central","plateau","widePad","oblongPad",2,3,4,5] as const){
            yield;
            const next=combinedChoices(shape);
            const placements=yield* sampleDraftMounds(outline,edges,next,baseZones,survey.profiles,features,cornerSetback,measuredReceiving);
            if (placements[selected.index] && edges.every(e=>!next[e.index]?.inwardLayout || !!placements[e.index]))
                fits.set(shape,placements[selected.index]);
        }
        return fits;
    },[choices,selected,measuredReceiving,features,baseZones,edges,outline,survey.profiles,cornerSetback,browseSpacing,sharePrompt],
        combineEdge===selected.index && !automaticDefault && !!measuredReceiving && donors.length>0 && (receiverVolume??0)>=.5 && !subsections.length &&
        (interiorConstruction || fittedIndependent || shoulderClearsNodes));
    useEffect(()=>{setMergeReview(false);setMergeShape(undefined)},[choices,selected.index,browseSpacing]);
    const inwardOptions = receivingReview?.layouts;
    const multipleAvailable = !!receivingReview?.counts.get("auto")?.length || !!receivingReview?.counts.get("spread")?.length || !!receivingReview?.counts.get("cluster")?.length;
    const noDestination = !multipleAvailable && !mergeJob.value?.size && inwardOptions?.size === 0 && (receiverVolume ?? 0) >= .5;
    const relocationMessage = receivingReview?.conflict || (noDestination
        ? `Edge ${selected.index + 1}: no mound layout fits ${Math.round(receiverVolume!).toLocaleString()} cubic m. Check the width and spacing limits below. ${choice.treatment === "hybrid" ? "Shorten the subsection or try a steeper slope." : "Try a steeper slope or free up interior space."}`
        : `Edge ${selected.index + 1}: choose a waste destination before saving.`);
    const planReceivingJob = usePreviewJob(function* () {
        const { distances } = gradingMinimums;
        if (!showReceivingDistances || !features || distances.slopes.length < 2 || wasteForInterior < .5)
            return undefined;
        const slot = distances.slopes.find(slope => slope.edge.index === selected.index && slope.run.innerRun > 0) ??
            distances.slopes.find(slope => slope.run.innerRun > 0);
        if (!slot) return undefined;
        const grade = slot.edge.index === selected.index ? choice : choices[slot.edge.index];
        if (!grade) return undefined;
        const dimensions = new Map<InwardLayout, MoundSpace>();
        const layouts = yield* sampleMoundLayouts(outline, slot.edge, grade, wasteForInterior, baseZones, features, [], 7, false, dimensions);
        return { dimensions, layouts, edge: slot.edge.index };
    }, [gradingMinimums.distances, wasteForInterior, showReceivingDistances, features, selected.index, choice, choices, outline, baseZones], !automaticDefault);
    const planReceivingReview = planReceivingJob.value;
    const recordedReceiver = useMemo(() => survey.completedReceiver && mapPoint(survey.completedReceiver), [survey.completedReceiver]);
    const bounds = useMemo(() => getBounds(outline.concat(zones.flatMap(zone => zone.points))), [outline, zones]);
    const screen = useMemo(() => draftScreen(outline, zones, recordedReceiver), [outline, zones, recordedReceiver]);
    const gradingConflict: ConversionPreviewAssessment | undefined = screen.sharedReceivers > 0
        ? { status: "Draft needs review", reason: "Multiple edges use the same receiving cell. Check its combined capacity before assessing this use.", blocked: true }
        : screen.overlaps ? { status: "Draft needs review", reason: "Grading bands overlap. Resolve their combined profile before assessing this use.", blocked: true }
        : undefined;
    const areaShare=screen.outsideReview;
    const areaNote=areaShare==null?"Survey detail insufficient":Math.round(areaShare*100)+"% outside work zones";
    const gradeNote=screen.receivers.length+" receiving areas. "+features?.length+" mapped constraints. ";
    const assessments = {
        meadow: gradingConflict ?? { status: areaNote, reason: gradeNote+"Check the planned paths, cap drainage and safe access on the accepted grade." },
        solar: gradingConflict ?? { status: areaNote, reason: gradeNote+"Verify a continuous level area in the approved design, plus cap depth, access and settlement." },
    };
    // The editor legend follows its displayed layers. The compact Pre-capping card is separate.
    const constraints = useMemo(() => features && platPaths(
        features.filter(feature => feature.kind !== 8)), [features]);
    const activeLayers = platLayers.filter((_, index) => constraints?.[index]);
    const optionsJob = usePreviewJob(function* () {
        const blockers = (candidate: EdgeChoice) => features ? platBlockers(selected, candidate, survey.cells, features, survey.profiles) : [];
        const geometryReason = (candidate: EdgeChoice): string => {
            if (!candidate.ratio) return "";
            if (candidate.treatment === "hybrid" && survey.profiles?.terrain &&
                !measuredHybrid(selected, candidate, survey.profiles)?.complete) return missingHybridProfile;
            if (!edgeGradeRuns(selected, candidate, survey.profiles)) return "Conduct a plat survey to record heights for this edge.";
            const geometry = slopeOutsideSurvey(outline, getZones([selected], { [selected.index]: candidate }, survey.cells, survey.profiles),
                survey.profiles?.terrain?.[3]?.surveyRun);
            if (geometry) return geometry;
            const result = calculatePreviewMinimums(outline, edges, { ...choices, [selected.index]: candidate },
                survey.profiles, undefined, undefined, selected.index);
            const failure = result.checks[selected.index].find(distanceCheckFails);
            return failure ? describeDistanceCheck(failure) : "";
        };
        const otherZones = baseZones.filter(zone => zone.edge.index !== selected.index);
        const reserved = Object.entries(displayedMounds).filter(([edge]) => +edge !== selected.index)
            .flatMap(([, mounds]) => mounds);
        const receivingCache = new Map<string, string>();
        const receivingReason = function* (candidate: EdgeChoice): Generator<void, string> {
            const spanKey = candidate.ratio + "/" + (candidate.section?.join(",") ?? "full");
            if (receivingCache.has(spanKey)) return receivingCache.get(spanKey)!;
            const problem = yield* checkReceiving(candidate);
            receivingCache.set(spanKey, problem);
            return problem;
        };
        const checkReceiving = function* (candidate: EdgeChoice): Generator<void, string> {
            if (!features || readOnlyPreview) return "";
            const amount = estimateEdgeBalance(selected, candidate, survey.profiles);
            if (!amount?.measured) return "Conduct a plat survey to measure this inward cut.";
            if (amount.surplus < .5) return "The surveyed slope has no measurable waste move.";
            const bands = getZones([selected], { [selected.index]: candidate }, survey.cells, survey.profiles);
            const zones = [...otherZones, ...bands];
            const missingLayout = (volume: number, estimate: boolean) => {
                const why = "No tested arrangement clears the boundary, slopes and protected areas.";
                return `No receiving layout fits ${Math.round(volume).toLocaleString()} m³ of ${estimate ? "estimated" : "measured"} waste. ${why}`;
            };
            const quickFailure = function* () {
                const preliminary = yield* sampleMoundLayouts(outline, selected, candidate, amount.surplus, zones, features, reserved, 7, false, undefined, undefined, undefined, true);
                return preliminary.size ? "" : (yield* explainReceivingConflict(candidate, amount.surplus, zones, 7)) ||
                    missingLayout(amount.surplus, true);
            };
            if (physicalPreview || editorEarthwork || subsections.length > 0) return yield* quickFailure();
            const actual = yield* sampleGradingEarthwork(outline, edges, { ...choices, [selected.index]: candidate },
                survey.profiles, features, surveyedBounds, undefined, undefined, shoulderClearsNodes);
            const measuredAlone = () => sampleGradingEarthwork(outline, edges, { [selected.index]: candidate },
                survey.profiles, features, surveyedBounds);
            if (!actual || actual.blockers.length) {
                const alone = yield* measuredAlone();
                if (alone?.surplus && !alone.blockers.length &&
                    !(yield* sampleMoundLayouts(outline, selected, candidate, alone.surplus, bands, features, [], 7, false, undefined, undefined, undefined, true)).size)
                    return missingLayout(alone.surplus, false);
                return yield* quickFailure();
            }
            const volume = actual.changes.reduce((cut, cell) => cell.edge === selected.index && cell.units < 0
                ? cut - cell.units * actual.unitVolume : cut, 0);
            if (volume < .5) return "The surveyed slope has no measurable waste move.";
            const layout = yield* sampleMoundLayouts(outline, selected, candidate, volume, zones, features, reserved, 7, false, undefined, undefined, undefined, true);
            if (layout.size) return "";
            return (yield* explainReceivingConflict(candidate, volume, zones, 7)) || missingLayout(volume, false);
        };
        const screened = new Map<string, ScreenedChoice>();
        const screenChoice = function* (candidate: EdgeChoice): Generator<void, ScreenedChoice> {
            yield;
            const key = `${candidate.treatment}/${candidate.ratio ?? candidate.width}/${candidate.receiver}/${candidate.section?.join(",") ?? ""}`;
            const previous = screened.get(key);
            if (previous) return previous;
            const whole = { ...candidate, section: undefined };
            const blockedBy = blockers(whole);
            const conflicts = new Set(blockedBy);
            const inward = candidate.treatment === "inward";
            const sections = features && !inward ? platClearSections(selected, whole, survey.cells, blockedBy, features, conflicts, survey.profiles)
                .filter(section => {
                    const sub = { ...whole, section };
                    return !geometryReason(sub) && !blockers(sub).length;
                }) : [];
            const wholeGeometryIssue = geometryReason(whole);
            const receivingIssue = inward && whole.ratio && !blockedBy.length && !wholeGeometryIssue ? yield* receivingReason(whole) : "";
            const wholeEdgeBuildable = blockedBy.length === 0 && !wholeGeometryIssue && !receivingIssue;
            if (inward && whole.ratio && features && (blockedBy.length || wholeGeometryIssue || receivingIssue)) {
                const ranges=yield* inwardRanges(selected,whole,outline,survey.cells,features,survey.profiles);
                const minimum=Math.ceil(16*sectionCount(selected)/selected.length);
                for(const section of longestSpans(ranges,minimum)){
                    yield;
                    const grade={...whole,section};
                    if(geometryReason(grade) || blockers(grade).length)continue;
                    const issue=yield* receivingReason(grade);
                    if(issue)continue;
                    const fit={blockedBy,candidate:grade,sections:[section],wholeEdgeBuildable:false,conflicts:[],reason:""};
                    screened.set(key,fit);
                    return fit;
                }
            }
            const chosenSectionBlockers = candidate.section && blockedBy.length ? blockers(candidate) : [];
            for (const blocker of chosenSectionBlockers) conflicts.add(blocker);
            const reason = inward ? wholeGeometryIssue || receivingIssue : geometryReason(candidate);
            const clear = !inward && candidate.section && !reason && !chosenSectionBlockers.length ? candidate :
                wholeEdgeBuildable ? whole :
                    sections.length ? { ...whole, section: sections[0] } : undefined;
            // A missing crest at one end need not rule out a measured hybrid
            // in the middle. Use the same station grid as the automatic fit.
            if (!clear && whole.treatment === "hybrid" && whole.ratio && features && survey.profiles?.terrain?.[3]) {
                const count = sectionCount(selected);
                const { low, high } = boundsFor(selected, whole);
                const ranges = platClearSections(selected, whole, survey.cells, blockedBy, features, undefined, survey.profiles);
                const spans: EdgeSection[] = ranges.length ? ranges.map(([a,b]): EdgeSection =>
                    [Math.max(low,a), Math.min(high,b)]) : [[low,high]];
                const samples = survey.profiles.terrain[2][selected.index];
                if (samples) yield* prepareTerrainStationIndex(samples);
                for (const section of longestSpans(spans, Math.ceil(6 * count / selected.length))) {
                    yield;
                    if (takenSections.some(other => subsectionsOverlap(section, other))) continue;
                    const grade = { ...whole, section };
                    if (hybridBuildingConflict(selected, section, features, survey.profiles.terrain[3].step) ||
                        !measuredHybrid(selected, grade, survey.profiles)?.complete || blockers(grade).length ||
                        slopeOutsideSurvey(outline, getZones([selected], { [selected.index]: grade }, survey.cells,
                            survey.profiles), survey.profiles.terrain[3].surveyRun)) continue;
                    const work = yield* sampleGradingEarthwork(outline, edges, { [selected.index]: grade },
                        survey.profiles, features, surveyedBounds, undefined, undefined, true);
                    if (!work || work.blockers.length || !measuredHybridWork(work.changes, selected.index) ||
                        measuredFenceCheck(selected, work, survey.profiles, features).issue) continue;
                    const fit = { blockedBy: [], candidate: grade, sections: [section], wholeEdgeBuildable: false, conflicts: [], reason: "" };
                    screened.set(key, fit);
                    return fit;
                }
            }
            const result = { blockedBy, candidate: clear, sections, wholeEdgeBuildable, conflicts: [...conflicts], reason };
            screened.set(key, result);
            return result;
        };
        const ratioOrder = [choice.ratio ?? 4, ...ratios.filter(ratio => ratio !== (choice.ratio ?? 4))];
        const treatmentOption = function* ({ id, label }: typeof treatments[number]) {
            const key = `treatment/${id}`;
            if (id === "wall") return { id, key, label, blockedBy: [], conflicts: [], candidate: undefined };
            if (id === "keep") return { id, key, label, ...(yield* screenChoice(defaultChoice)) };
            const requested: EdgeChoice = { treatment: id, width: 16, receiver: id === "inward" ? "interior" : "near",
                section: id === "inward" ? undefined : choice.section };
            const conflicts = new Set<PlatFeature>();
            let missingDestination = "";
            let last: ScreenedChoice = { blockedBy: [], conflicts: [], sections: [], wholeEdgeBuildable: false };
            for (const ratio of ratioOrder) {
                last = yield* screenChoice({ ...requested, ratio });
                const section = last.candidate?.section;
                if (last.candidate && (takenSections.length === 0 || id === "inward" && !activeSubsection ||
                    section && !takenSections.some(other => subsectionsOverlap(section, other))))
                    return { id, key, label, ...last };
                for (const feature of last.conflicts) conflicts.add(feature);
                if (last.reason && isReceivingIssue(last.reason) &&
                    (!missingDestination || last.reason.startsWith("Too much waste to relocate "))) missingDestination = last.reason;
            }
            return { id, key, label, ...last, candidate: undefined, conflicts: [...conflicts],
                reason: missingDestination || last.reason };
        };
        const treatmentsScreen = [];
        for (const entry of treatments) {
            if (facilityFrontage && (entry.id === "outward" || entry.id === "hybrid")) continue;
            treatmentsScreen.push(yield* treatmentOption(entry));
        }
        const slopeOption = function* (ratio: number) {
            // A different ratio must be screened against the edge, not yesterday's manually shortened span.
            const candidate = { ...choice, ratio, inwardLayout: undefined, section: choice.treatment === "inward" ||
                !takenSections.length ? undefined : choice.section };
            const screened = yield* screenChoice(candidate);
            const conflicts = blockers(candidate);
            const alternate = screened.candidate?.section;
            const canUseAlternate = alternate && !takenSections.some(other => subsectionsOverlap(alternate, other));
            return { ...screened, key: `ratio/${ratio}`, label: gradeLabel(ratio), ratio,
                conflicts: conflicts.length ? conflicts : screened.conflicts,
                candidate: !screened.reason && conflicts.length === 0 && candidate.section ? candidate :
                    takenSections.length > 0 && !canUseAlternate ? undefined : screened.candidate };
        };
        const slopeOptions = [];
        for (const ratio of ratios) slopeOptions.push(yield* slopeOption(ratio));
        const selectedScreen = yield* screenChoice(choice);
        const sections = selectedScreen.sections;
        const inward = treatmentsScreen.find(option => option.id === "inward");
        const inwardUnavailableReason = inward && "reason" in inward && isIntrinsicReceivingLimit(inward.reason) ? inward.reason : undefined;
        return { treatments: treatmentsScreen.filter(option => !("reason" in option) || !isIntrinsicReceivingLimit(option.reason)),
            inwardUnavailableReason,
            current: blockers(choice),
            sections: sections.filter(section => !takenSections.some(other => subsectionsOverlap(section, other))),
            wholeEdgeBuildable: selectedScreen.wholeEdgeBuildable,
            slopes: slopeOptions.filter(option => !isIntrinsicReceivingLimit(option.reason)) };
    }, [selected, choice, choices, edges, survey.cells, survey.profiles, outline, features, readOnlyPreview, takenSections, baseZones,
        displayedMounds, activeSubsection, physicalPreview, editorEarthwork, subsections.length, surveyedBounds, shoulderClearsNodes,
        facilityFrontage], !automaticDefault);
    const optionResult = optionsJob.value;
    // These two actions need no terrain data, even after a cancelled scan.
    const instantTreatments = treatments.filter(t => t.id === "keep" || t.id === "wall").map(({id,label}) => ({
        id, label, key: "treatment/"+id, blockedBy: [] as PlatFeature[], conflicts: [] as PlatFeature[],
        candidate: id === "keep" ? defaultChoice : undefined, reason: ""
    }));
    const optionScreen = { ...(optionResult ?? { current: [], sections: [], wholeEdgeBuildable: false, slopes: [] }),
        treatments: [...(optionResult?.treatments ?? instantTreatments)] };
    const fittedAdaptive = selected && choice.treatment === "outward" ? adaptiveFit(optionScreen.slopes, sectionCount(selected)) : undefined;
    const showSubsectionPlanner = subsectionDrafts.length > 0;
    const subsectionGaps = useMemo(() => {
        if (!subsections.length || !features || !surveyedBounds) return [];
        return [...new Set(subsections.map(section => section.edge))].flatMap(edge =>
            platSubsectionGaps(edges[edge], [choices[edge], ...subsections.filter(section => section.edge === edge).map(section => section.grade)],
                survey.profiles, features, surveyedBounds).map(gap => ({ ...gap, edge })));
    }, [subsections, features, surveyedBounds, edges, choices, survey.profiles]);
    const subsectionReview = useMemo(() => {
        if (subsections.length === 0) return;
        const groupedEdges = [...new Set(subsections.map(entry => entry.edge))];
        const plans = [...groupedEdges.map(edge => ({ id: 0, edge, grade: choices[edge] })), ...subsections];
        const status: Record<string, string> = {};
        const ready = new Set<string>();
        let cut = 0, topsoil = 0, wasteFill = 0, measured = true;
        for (const { id, edge, grade } of plans) {
            const key = `${edge}:${id}`;
            const amount = estimateEdgeBalance(edges[edge], grade, survey.profiles);
            const mounds = id === 0 ? displayedMounds[edge] : subsectionMounds[id];
            if (!amount?.measured) {
                status[key] = "Needs terrain survey";
                if (edge === selected.index) measured = false;
                continue;
            }
            if (edge === selected.index) {
                cut += amount.cut;
                if (grade.treatment === "outward") topsoil += amount.fill;
                if (grade.treatment === "hybrid") wasteFill += amount.fill;
            }
            if (features && platBlockers(edges[edge], grade, survey.cells, features, survey.profiles).length > 0)
                status[key] = "Review nearby obstacles";
            else if (grade.treatment === "inward" && amount.surplus < .5)
                status[key] = "This slope has no measurable waste move";
            else if (amount.surplus >= .5 && !mounds?.length)
                status[key] = "Choose a waste destination";
            else if (!reviewedSubsections.has(key))
                status[key] = "Review and select the grading choices";
            else {
                status[key] = "Choices complete";
                ready.add(key);
            }
        }
        return { status, ready, pending: plans.length - ready.size,
            totals: measured ? { cut, topsoil, wasteFill } : undefined };
    }, [choices, selected.index, edges, subsections, survey.cells, survey.profiles, features, displayedMounds, subsectionMounds, reviewedSubsections]);
    const subsectionsJob = usePreviewJob(function* () {
        if (physicalPreview || editorEarthwork || !subsections.length) return {};
        const primary = edges.filter(edge => choices[edge.index]?.treatment && choices[edge.index].treatment !== "keep")
            .map(edge => ({ edge: edge.index, grade: choices[edge.index] }));
        if (primary.some(({ grade }) => !grade.ratio || (grade.treatment !== "outward" && grade.treatment !== "hybrid")) ||
            subsections.some(({ edge, grade }) => grade.treatment !== choices[edge]?.treatment || !grade.ratio)) return {};
        const plans = [...primary, ...subsections];
        const openEnd = plans.find(({ edge, grade }) => !fitsEnds(edges[edge], grade));
        if (openEnd) return { issue: `Shorten Edge ${openEnd.edge + 1} beside the adjoining graded edge for a fence return.`, sections: [] };
        const sections = [];
        for (const { edge, grade } of plans) {
            sections.push(yield* sampleGradingEarthwork(outline, edges, { [edge]: grade },
                survey.profiles, features, surveyedBounds, undefined, undefined, true));
        }
        const blocked = sections.findIndex(part => !part || part.blockers.length > 0 ||
            !part.changes.some(cell => cell.region === 1 || cell.region === 3));
        if (blocked >= 0) return { issue: sections[blocked]?.blockers[0] ??
            `A subsection on Edge ${plans[blocked].edge + 1} needs measurable outward fill.`, sections };
        const occupied = new Map<string, number>();
        for (let index = 0; index < sections.length; index++) {
            const { edge, grade } = plans[index];
            const section = sections[index]!;
            if (features) {
                yield;
                const check = measuredFenceCheck(edges[edge], section, survey.profiles, features);
                if ("fence" in check && check.fence && check.issue) return { issue: `Edge ${edge + 1}. ${check.issue} Shorten this subsection.`, sections };
            }
            if (grade.treatment === "hybrid" && !measuredHybridWork(section.changes, edge))
                return { issue: `Edge ${edge + 1}. ${missingHybridProfile}`, sections };
            let cells = 0;
            for (const cell of section.changes) {
                if (++cells % 64 === 0) yield;
                const key = `${cell.x},${cell.z}`, previous = occupied.get(key);
                if (previous !== undefined) return { issue: `Shoulder sections on Edge ${plans[previous].edge + 1} and Edge ${plans[index].edge + 1} share a terrain sample. Shorten a subsection.`, sections };
                occupied.set(key, index);
            }
        }
        return { issue: "", sections };
    }, [physicalPreview, editorEarthwork, subsections, outline, edges, choices, survey.profiles, features, surveyedBounds]);
    const measuredSubsections = subsectionsJob.value;
    const subsectionShoulders = measuredSubsections?.sections && measuredSubsections.issue !== undefined
        ? { issue: measuredSubsections.issue, sections: measuredSubsections.sections } : undefined;
    const approvalPending = changedEdges.length > 0 &&
        (subsections.length ? !measuredSubsections : !measuredEarthwork) || needsMounds && !placedMounds;
    const subsectionFailure = subsections.length > 0 && (
        !physicalPreview ? subsectionShoulders?.issue ?? (subsectionShoulders ? "" :
            "Use outward or hybrid on all active edges, and match each subsection to its edge type.") :
        subsections.some(({ grade }) => grade.treatment !== "inward") ? "Review the clear sections here. This build cannot place multiple outward or hybrid subsections." :
        physicalReason || (subsections.some(({ edge, grade }) =>
            choices[edge]?.treatment !== "inward" || grade.treatment !== "inward" || !grade.ratio || !grade.section)
            ? "Choose a fitted inward slope for every subsection on this edge." : ""));
    const slopeConflicts = useMemo(() => opposingSlopeConflicts(gradingMinimums.distances), [gradingMinimums]);
    const overlapRows = comparison && showOverlap ? slopeConflicts.flatMap(span => {
        const run = gradingMinimums.distances.slopes.find(s => s.edge.index === span.edge)!.run.innerRun;
        const opposite = span.required - run;
        return [
            { span, left: run, right: opposite, label: "Keep both proposed slopes" },
            { span, left: run, right: 0, label: "Leave Edge " + (span.other + 1) + " as-is" },
            { span, left: 0, right: opposite, label: "Leave Edge " + (span.edge + 1) + " as-is" }
        ];
    }) : [];
    const scenario = overlapRows[overlapScenario] ?? overlapRows[0];
    const minimumFailure = useMemo(() => {
        const describeFailure = (index: number, checks: readonly GradingDistanceCheck[]) => {
            const failure = checks.find(distanceCheckFails);
            return failure ? `Edge ${index + 1} · ${describeDistanceCheck(failure)}` : "";
        };
        for (const edge of edges) {
            const failure = describeFailure(edge.index, gradingMinimums.checks[edge.index]);
            if (failure) return failure;
        }
        if (!subsections.length) return "";
        const additional = activeSubsection ? [...subsections, { edge: edgeIndex, grade: choices[edgeIndex] }] : subsections;
        for (const { edge, grade } of additional) {
            const minimums = calculatePreviewMinimums(outline, edges, { ...choices, [edge]: grade },
                survey.profiles, features, surveyedBounds, edge);
            const failure = describeFailure(edge, minimums.checks[edge]);
            if (failure) return failure;
        }
        return "";
    }, [edges, gradingMinimums, subsections, activeSubsection, edgeIndex, choices, outline, survey.profiles, features, surveyedBounds]);
    const unconnectedCorner = finish.find(join => join.status === "as-is" && !join.fence.length);
    const unconnectedGap = subsectionGaps.find(gap => !gap.fence.length);
    const connectedOutward = !physicalPreview && !editorEarthwork && subsections.length === 0 &&
        changedEdges.length === 2 && changedEdges.every(grade => grade.treatment === "outward" && !!grade.ratio) &&
        edges.some((outgoing, node) => {
            const incoming = edges[(node + edges.length - 1) % edges.length];
            return cornerTreatment(incoming, choices[incoming.index], true) === "outward" &&
                cornerTreatment(outgoing, choices[outgoing.index], false) === "outward";
        });
    const frontageConflict = frontageEdges?.find(edge => choices[edge]?.treatment === "outward" || choices[edge]?.treatment === "hybrid");
    const previewOnlyLayout = !physicalPreview && !editorEarthwork && changedEdges.length > 0 &&
        !connectedOutward && !interiorConstruction && !mixedShoulder && !independentShoulders && !subsections.length;
    const missingShoulders = fittedIndependent && earthwork ? exteriorEdges.filter(edge =>
        !earthwork.changes.some(cell => cell.edge === edge.index && (cell.region === 1 || cell.region === 3)))
        .map(edge => edge.index + 1) : [];
    const firstOverlap=slopeConflicts[0];
    const overlapText=firstOverlap ? "Edges "+(firstOverlap.edge+1)+" and "+(firstOverlap.other+1)+" overlap by "+distanceLabel(firstOverlap.required-firstOverlap.available)+". Shorten a subsection or choose a steeper slope." : "";
    const choiceFailure = readOnlyPreview ? ""
        : overlapText ? overlapText
        : [...curves.keys()].some(i => choices[i] && choices[i].treatment !== "keep" &&
            (i!==curves.get(i)!.first || choices[i].treatment!=="inward" || !!choices[i].section)) || subsections.some(s=>curves.has(s.edge))
            ? "This older plan grades part of a curve. Choose a fresh recommendation or skip grading to keep that bend intact."
        : approvalPending ? "Checking grading quantities and clearance…"
        : measuredEarthwork?.fenceIssue ? measuredEarthwork.fenceIssue
        : frontageConflict !== undefined ? `Edge ${frontageConflict + 1} serves the landfill building or its access. Choose inward or keep it as is.`
        : connectedOutward ? (!features || !surveyedBounds || !survey.profiles?.length
            ? "Conduct a plat survey to calculate the connected outward grade." : "")
        : unconnectedCorner ? `Corner ${unconnectedCorner.node + 1} has no clear route between the two shoulder fences. Adjust either edge to make room.`
        : unconnectedGap ? `Edge ${unconnectedGap.edge + 1} has no clear fence route around ${unconnectedGap.obstacles.join(", ") || "the unchanged subsection"}.`
        : subsections.length && changedEdges.some(g=>g.inwardLayout==="uniform") ? "Uniform spread requires one section per edge. Select a different destination or remove the extra subsection."
        : subsectionReview?.pending ? `Finish reviewing ${subsectionReview.pending} ${subsectionReview.pending === 1 ? "subsection" : "subsections"}.`
        : subsections.length > 0 ? subsectionFailure || minimumFailure
        : mixedConstruction && sharedConstructionIssue ? sharedConstructionIssue
        : needsIndependentTrim ? `Edge ${needsIndependentTrim.index + 1} reaches a corner. This plan builds separate shoulders, so the fence needs space at both ends to return to the original boundary. Choose Find a buildable subsection on Edge ${needsIndependentTrim.index + 1}.`
        : mixedShoulder && !shoulderClearsNodes ? `Leave room for the fence where Edge ${mixedShoulder.index + 1} meets another graded side.`
        : minimumFailure || (mixedConstruction ? physicalReason : (missingMoundEdge?.index === selected.index && inwardOptions ? relocationMessage : moundReason) || physicalReason) ||
            (previewOnlyLayout ? "This layout is available for review. Choose a supported grade to save the plan." : "") ||
            (fittedIndependent && !earthwork ? "The terrain calculation is missing. Run the plat survey again."
                : fittedIndependent && earthwork?.blockers.length ? earthwork.blockers[0]
                : missingShoulders.length ? `${missingShoulders.length === 1 ? "Edge" : "Edges"} ${missingShoulders.join(", ")}: the slope calculation produced no outside shoulder. Try Find a buildable subsection or change the slope.` : "") ||
            (mixedShoulder && (!earthwork?.changes.some(cell => cell.region === 1 || cell.region === 3) || earthwork.blockers.length)
                ? earthwork?.blockers[0] ?? "Run a plat survey and choose a clear stretch where the slope can extend outside the landfill." : "") ||
            (interiorConstruction && (!earthwork?.changes.length || earthwork.blockers.length)
                ? earthwork?.blockers[0] ?? "Conduct a plat survey to measure the inward cut." : "") ||
            (!dirty && !values && !choiceMade ? "Choose a grading option first." : "");
    const outwardQuoteMissing = !connectedOutward && !subsectionShoulders && changedEdges.some(grade => grade.treatment === "outward") &&
        (!earthwork ||
            !exteriorHeights && gradingMinimums.exteriorTransitions.some(join => join.status !== "as-is"));
    const hybridJoinMissing = !subsectionShoulders && gradingMinimums.exteriorTransitions.some(join => join.material === "waste" &&
        join.status !== "as-is" && !join.needsDifferentSections && (!exteriorHeights || !earthwork));
    const needsConsent = !automaticDefault && (needsMounds || subsections.some(x=>!!x.grade.inwardLayout));
    const [consent,setConsent] = useState(false);
    useEffect(()=>setConsent(false),[choices,subsections,signature]);
    const consentMissing = needsConsent && !consent;
    const approveReason = sharePrompt ? "Choose a combined or separate destination." : mergeReview ? "Confirm the combined layout or keep your previous choice." : readOnlyPreview ? "The approved grade uses the previous boundary. This survey previews the resized site."
        : choiceFailure || (surveyProgress > 0 ? "Wait for the current plat survey to finish."
        : !signature ? "Record the landfill outline with Conduct plat survey."
        : outwardQuoteMissing ? "Survey the outward sections and corners before confirming the topsoil estimate."
        : hybridJoinMissing ? "Survey the hybrid corner before confirming its waste routes."
        : !dirty && !selectedDefault && !connectedOutward && !interiorConstruction && !mixedShoulder && !fittedIndependent
            ? "Change an edge or use the recommended plan." : "");
    const approvalInRed = approvalAttempted && !!choiceFailure;
    const highlightMounds = approvalAttempted && missingMoundEdge?.index === selected.index;
    useLayoutEffect(() => {
        if (highlightMounds && moundRequest) relocation.current?.scrollIntoView?.({ block: "center" });
    }, [highlightMounds, moundRequest, receiverVolume]);
    useEffect(() => { if (!choiceFailure) setApprovalAttempted(false); }, [choiceFailure]);
    const unavailableOptions = [...optionScreen.treatments, ...optionScreen.slopes]
        .filter(option => !option.candidate && (option.conflicts.length > 0 || "ratio" in option ||
            ("reason" in option && !!option.reason && ["inward", "outward", "hybrid"].includes(option.id))));
    const inspection = unavailableOptions.find(option => option.key === inspectKey);
    const inspectedChoice: EdgeChoice | undefined = inspection && ("ratio" in inspection
        ? { ...choice, ratio: inspection.ratio }
        : { ...defaultChoice, treatment: inspection.id, ratio: ratios[0], receiver: inspection.id === "inward" ? "interior" : "near" });
    const inspectedMinimums = useMemo(() => {
        if (!inspectedChoice) return undefined;
        return calculatePreviewMinimums(outline, edges, { ...choices, [edgeIndex]: inspectedChoice },
            survey.profiles, features, surveyedBounds, edgeIndex);
    }, [inspection, choice, outline, edges, choices, edgeIndex, survey.profiles, features, surveyedBounds]);
    const conflictPath = useMemo(() => inspection ? platPaths(inspection.conflicts).join("") : "", [inspection]);
    const blockedPath = useMemo(() => {
        const matching = optionScreen.current.length ? optionScreen.current : optionScreen.treatments.flatMap(option => option.blockedBy);
        return platPaths(matching).join("");
    }, [optionScreen]);
    const conflictNames = inspection ? [...new Set(inspection.conflicts.map(platFeatureName))] : [];
    const farmKeys = [...new Set(inspection?.conflicts.flatMap(f => f.farmKey ? [f.farmKey] : []) ?? [])];
    const displayBounds = inspection ? getBounds([
        [bounds.minX, bounds.minZ], [bounds.maxX, bounds.maxZ],
        ...inspection.conflicts.flatMap(obstacle => [[obstacle.minX, obstacle.minZ], [obstacle.maxX, obstacle.maxZ]] as MapPoint[]),
    ]) : bounds;

    useEffect(() => {
        if (!approved || automaticDefault) return;
        const confirmation = setTimeout(cancel, 1000);
        return () => clearTimeout(confirmation);
    }, [approved, automaticDefault, cancel]);
    useEffect(() => {
        if (!saving) { setShowSaving(false); return; }
        const delay = window.setTimeout(() => setShowSaving(true), 150);
        return () => window.clearTimeout(delay);
    }, [saving]);

    useLayoutEffect(() => {
        const anchor = document.activeElement as HTMLElement | null;
        tooltip?.hide();
        dialog.current?.focus();
        return () => { if (anchor && document.documentElement.contains(anchor)) anchor.focus(); };
    }, [tooltip, view]);

    const markSubsectionReviewed = () => {
        if (subsectionDrafts.length === 0) return;
        setReviewedSubsections(previous => new Set([...previous, `${edgeIndex}:${activeSubsection?.id ?? 0}`]));
    };
    const update = (change: Partial<EdgeChoice>) => {
        if(lateOutward && (!editableEdge(edgeIndex) || change.treatment && !["keep","outward"].includes(change.treatment)))return;
        const updated = { ...choice, ...change, sharedCentral: false };
        const section = updated.section;
        if ((activeSubsection || takenSections.length > 0) && (!section || takenSections.some(other => subsectionsOverlap(section, other))))
            return;
        setSelectedDefault(false);
        setChoiceMade(true);
        setFitFeedback("");
        markSubsectionReviewed();
        setInspectKey(undefined);
        if (activeSubsection)
            setSubsections(previous => previous.map(entry => entry.id === activeSubsection.id ? { ...entry, grade: updated } : entry));
        else setChoices(previous => ({ ...previous, [edgeIndex]: updated }));
    };
    const chooseTreatment = (option: { candidate?: EdgeChoice; blockedBy: readonly PlatFeature[]; sections?: EdgeSection[] }) => {
        const candidate = option.candidate;
        if (!candidate) return;
        if (candidate.treatment === "inward" && !activeSubsection && subsectionDrafts.length > 0) {
            setSubsections(previous => previous.filter(section => section.edge !== edgeIndex));
            setReviewedSubsections(previous => new Set([...previous].filter(key => !key.startsWith(`${edgeIndex}:`))));
            setChoices(previous => ({ ...previous, [edgeIndex]: { ...candidate, inwardLayout: undefined } }));
            setSelectedDefault(false);
            setChoiceMade(true);
            selectEdge(edgeIndex);
            return;
        }
        if (!readOnlyPreview && (candidate.treatment === "outward" || candidate.treatment === "hybrid") && subsectionDrafts.length === 0 &&
            option.blockedBy.length > 0 && option.sections && option.sections.length > 1) {
            applyClearSubsections(candidate, option.sections);
            return;
        }
        let section = candidate.section;
        if (editorEarthwork && subsectionDrafts.length === 0 &&
            (candidate.treatment === "outward" || candidate.treatment === "hybrid")) {
            const count = sectionCount(selected);
            const { low, high } = boundsFor(selected, candidate);
            const start = Math.max(low, section?.[0] ?? 0);
            const end = Math.min(high, section?.[1] ?? count);
            if (start < end) section = [start, end];
        }
        update({ ...candidate, section, ratio: candidate.ratio, inwardLayout: undefined });
        const extent = candidate.section ? `${sectionLabel(selected, candidate.section)} along the edge` : "the whole edge";
        setAdjustment(option.blockedBy.length > 0 ?
            `Fits ${extent} with a ${candidate.ratio ? gradeLabel(candidate.ratio) : `${candidate.width} m slope`}.` : "");
    };
    const setGroupOpen = (group: ChoiceGroup, open: boolean, reopen: ChoiceGroup[] = []) => {
        if (group === "section") setOpenSection(open ? groupKey(group) : undefined);
        setCollapsedGroups(previous => {
            const next = new Set(previous);
            if (open) next.delete(groupKey(group));
            else next.add(groupKey(group));
            for (const subsequent of reopen) next.delete(groupKey(subsequent));
            return next;
        });
    };
    const toggleGroup = (group: ChoiceGroup) => {
        setInspectKey(undefined);
        setGroupOpen(group, !groupOpen(group));
    };
    const selectSlope = (option: typeof optionScreen.slopes[number]) => {
        const candidate = option.candidate;
        if (!candidate) return;
        if (!readOnlyPreview && features && survey.profiles?.terrain?.[3] &&
            (candidate.treatment === "outward" || candidate.treatment === "hybrid")) {
            setInspectKey(undefined);
            setGroupOpen("section", false);
            void fitShoulderSubsection(candidate, true, true);
            return;
        }
        const changed = choice.ratio !== candidate.ratio || choice.section?.[0] !== candidate.section?.[0] ||
            choice.section?.[1] !== candidate.section?.[1];
        if (candidate.treatment==="inward" || changed || subsectionDrafts.length === 0 && option.blockedBy.length > 0 && option.sections.length > 1)
            chooseTreatment(option);
        else {
            setInspectKey(undefined);
            markSubsectionReviewed();
        }
        setGroupOpen("slope", false, changed ? ["singleMound", "dispersedMounds"] : []);
        slopeHeading.current?.querySelector("button")?.focus();
    };
    const selectEdge = (edge: number) => {
        if(!editableEdge(edge))return;
        setOpenSection(undefined);
        setInspectKey(undefined);
        setAdjustment("");
        setActiveSubsectionId(undefined);
        setShoulderPicker(undefined);
        setFitFeedback("");
        setEdgeIndex(curves.get(edge)?.first ?? edge);
    };
    const measuredEnds = boundsFor(selected, choice);
    const firstShoulderStation = choice.treatment==="inward"?0:measuredEnds.low;
    const shoulderCount = sectionCount(selected);
    const shoulderLimit = choice.treatment==="inward"?shoulderCount:measuredEnds.high;
    const canTrimInside = choice.treatment==="inward" && !!choice.ratio && shoulderCount>1;
    const canTrimShoulder = (choice.treatment === "outward" || choice.treatment === "hybrid") && !!choice.ratio && shoulderCount > 1;
    const shoulderSectionToEdit: EdgeSection = choice.section ?? [0, shoulderCount];
    const shoulderStations = shoulderPicker ? (shoulderPicker === "start"
        ? Array.from({ length: Math.max(0, Math.min(shoulderLimit, shoulderSectionToEdit[1] - 1) - firstShoulderStation + 1) },
            (_, i) => firstShoulderStation + i)
        : Array.from({ length: Math.max(0, shoulderLimit - shoulderSectionToEdit[0]) }, (_, i) => shoulderSectionToEdit[0] + i + 1)) : [];
    const shoulderDistance = (station: number) => distanceLabel(station * selected.length / sectionCount(selected));
    const fitShoulderSubsection = async (requested = choice, fitAroundBlockers = false, auto = false) => {
        const count = sectionCount(selected);
        const spacing = selected.length / count;
        const terrain = survey.profiles?.terrain;
        const ratio = requested.ratio;
        if (!ratio) return;
        const restart = { ...requested, section: undefined, inwardLayout: undefined };
        setShoulderPicker(undefined);
        setAdjustment("");
        const edgeLabel = `Edge ${selected.index + 1} at 1:${ratio}`;
        if (!features || !terrain?.[3]) {
            setFitFeedback(`${edgeLabel}: conduct a plat survey before fitting a subsection.`);
            return;
        }
        const {low, high} = boundsFor(selected, requested);
        if (low >= high) {
            setFitFeedback(`${edgeLabel}: the survey has no complete stretch between the two corner reserves.`);
            return;
        }
        const grid = terrain[3];
        const surveyedFeatures = features;
        let obstacle = "", geometryIssue = "", earthworkBlocker = "", fenceBlocker = "";
        const fits = function* (section: EdgeSection) {
            yield;
            const grade = { ...restart, section };
            if (grade.treatment === "hybrid") {
                const conflict = hybridBuildingConflict(selected, section, surveyedFeatures, grid.step);
                if (conflict) { geometryIssue ||= conflict; return false; }
                if (!measuredHybrid(selected, grade, survey.profiles)?.complete) {
                    earthworkBlocker ||= missingHybridProfile;
                    return false;
                }
            }
            if (auto && (section[1]-section[0])*spacing < 6) {
                geometryIssue ||= "A buildable stretch needs at least 6 m.";
                return false;
            }
            const blockers = platBlockers(selected, grade, survey.cells, features, survey.profiles);
            if (blockers.length) {
                obstacle ||= [...new Set(blockers.map(platFeatureName))].slice(0, 3).join(", ");
                return false;
            }
            if (fitAroundBlockers) {
                const issue = slopeOutsideSurvey(outline, getZones([selected], { [selected.index]: grade }, survey.cells, survey.profiles), grid.surveyRun);
                if (issue) {
                    geometryIssue ||= issue;
                    return false;
                }
            }
            const work = yield* sampleGradingEarthwork(outline, edges, { [selected.index]: grade }, survey.profiles,
                features, surveyedBounds, undefined, undefined, true);
            if (!work || work.blockers.length) {
                earthworkBlocker ||= work?.blockers.length ? `The terrain work crosses ${work.blockers.join(", ")}.`
                    : "The survey has too little terrain data to measure the required cut and fill.";
                return false;
            }
            if (!work.changes.some(cell => cell.edge === selected.index && (cell.region === 1 || cell.region === 3))) {
                earthworkBlocker ||= "The survey found no measurable outward fill in the candidate section.";
                return false;
            }
            yield;
            const { issue } = measuredFenceCheck(selected, work, survey.profiles, features);
            if (!issue && requested.treatment === "hybrid" && !measuredHybridWork(work.changes, selected.index)) {
                earthworkBlocker ||= missingHybridProfile;
                return false;
            }
            if (issue && !fenceBlocker) fenceBlocker = issue;
            if (!issue && requested.treatment === "hybrid") {
                // Match the editor's per-edge ledger after fitting adjacent grades and their joins.
                const trial = { ...choices, [selected.index]: grade };
                const joins = calculatePreviewMinimums(outline, edges, trial, survey.profiles, surveyedFeatures, surveyedBounds).exteriorTransitions;
                const exterior = exteriorHeights && joins.length
                    ? { joins, baselineHeight: (x: number, z: number) => exteriorHeights.get(`${x},${z}`) } : undefined;
                const combined = yield* sampleGradingEarthwork(outline, edges, trial, survey.profiles,
                    surveyedFeatures, surveyedBounds, undefined, exterior, true);
                if (!combined || combined.blockers.length) {
                    earthworkBlocker ||= combined?.blockers.length ? combined.blockers.join(", ") : "Missing combined terrain samples.";
                    return false;
                }
                const receiving = measuredReceivingSpace(combined, grid, trial, surveyedFeatures);
                const volume = receiving.volumes.get(selected.index) ?? 0;
                if (volume < .5) return true;
                const reserved = Object.entries(displayedMounds).filter(([i]) => +i !== selected.index)
                    .flatMap(([, mounds]) => mounds);
                const zones = [...baseZones.filter(z => z.edge.index !== selected.index),
                    ...getZones([selected], { [selected.index]: grade }, survey.cells, survey.profiles)];
                const layouts = yield* sampleMoundLayouts(outline, selected, grade, volume,
                    zones, surveyedFeatures, reserved, cornerSetback, false, undefined, receiving.terrainClear);
                if (!layouts.size) {
                    earthworkBlocker = `No mound layout fits the remaining ${Math.ceil(volume)} m³ after shoulder fill.`;
                    return false;
                }
            }
            return !issue;
        };
        const run = ++shoulderFitRun.current;
        setFittingShoulder(true);
        setFitFailed(false);
        setFitFeedback(`${edgeLabel}: checking slope, replacement fence and waste destination…`);
        const active = () => run === shoulderFitRun.current;
        await nextPreviewFrame();
        if (!active()) return;
        function* search() {
            const samples = terrain?.[2][selected.index];
            if (samples) yield* prepareTerrainStationIndex(samples);
            // Restart with the whole surveyed edge. Only the corner reserves and other saved subsections occupy room.
            const clear = fitAroundBlockers ? platClearSections(selected, restart, survey.cells,
                platBlockers(selected, restart, survey.cells, surveyedFeatures, survey.profiles), surveyedFeatures, undefined, survey.profiles) : [];
            let intervals: EdgeSection[] = (clear.length ? clear : [[low, high] as EdgeSection])
                .map(([start, end]): EdgeSection => [Math.max(low, start), Math.min(high, end)])
                .filter(([start, end]) => start < end);
            for (const occupied of takenSections)
                intervals = intervals.flatMap(([start, end]): EdgeSection[] => subsectionsOverlap([start, end], occupied)
                    ? ([[start, Math.min(end, occupied[0])], [Math.max(start, occupied[1]), end]] as EdgeSection[])
                        .filter(([a, b]) => a < b)
                    : [[start, end]]);
            const sections: EdgeSection[] = [];
            let checked = 0;
            let updated = performance.now();
            if (auto) {
                for (const range of longestSpans(intervals, Math.ceil(6 / spacing))) {
                    if (performance.now() - updated >= 350) {
                        setFitFeedback(`${edgeLabel} · Checking the longest available stretch. ${checked} ruled out.`);
                        updated = performance.now();
                    }
                    if (yield* fits(range)) return [range];
                    checked++;
                }
                return sections;
            }
            for (const [start, end] of intervals) {
                let best: EdgeSection | undefined;
                const minimumSpan = fitAroundBlockers ? 1 : sections.length ? sections[0][1] - sections[0][0] + 1 : 1;
                for (let span = end - start; span >= minimumSpan && !best; span--) {
                    for (let station = start; station + span <= end; station++) {
                        if (checked > 0 && performance.now() - updated >= 350) {
                            setFitFeedback(`${edgeLabel}: checked ${checked} candidate sections. Testing ${Math.round(span * spacing)} m next…`);
                            updated = performance.now();
                        }
                        const range: EdgeSection = [station, station + span];
                        const fit = yield* fits(range);
                        checked++;
                        if (fit) { best = range; break; }
                    }
                }
                if (best) {
                    if (!fitAroundBlockers) sections.length = 0;
                    sections.push(best);
                }
            }
            return sections;
        }
        let fitted: EdgeSection[] | undefined;
        try {
            fitted = await runPreviewCalculation(search(), active, fitFailed ? 60000 : previewTimeoutMs);
        } catch (error) {
            if (!active()) return;
            console.error("Landfill subsection fit failed", error);
            setFitFailed(true);
            setFitFeedback(`${edgeLabel}: ${error instanceof Error && error.message === previewTimeoutMessage
                ? previewTimeoutMessage : "The subsection check stopped before it finished."}`);
            return;
        } finally {
            if (active()) setFittingShoulder(false);
        }
        if (!active() || !fitted) return;
        const best = fitted[0];
        if (!best) {
            setFitFailed(true);
            const reason = fenceBlocker || earthworkBlocker || geometryIssue ||
                    (obstacle ? `The grading footprint hits ${obstacle}.` : "No unclaimed stretch remains between the corners.");
            setFitFeedback(`${edgeLabel}: no buildable subsection. ${reason}`);
            return;
        }
        if (fitted.length > 1) applyClearSubsections(requested, fitted);
        else if (choice.treatment !== requested.treatment || choice.ratio !== ratio ||
            !choice.section || choice.section[0] !== best[0] || choice.section[1] !== best[1])
            update({ ...requested, section: best, inwardLayout: undefined });
        setShoulderPicker(undefined);
        if (auto) {
            setGroupOpen("slope", false, ["singleMound", "dispersedMounds"]);
            setGroupOpen("section", false);
        }
        else if (fitAroundBlockers) setGroupOpen("section", true);
        setFitFeedback(`${edgeLabel}: selected ${fitted.map(section => sectionLabel(selected, section)).join(" and ")}. ` +
            "The selected ground fits the slope and replacement fence.");
    };
    const cancelShoulderFit = () => {
        shoulderFitRun.current++;
        setFittingShoulder(false);
        setFitFeedback("Subsection search canceled.");
    };
    const draftPacket = (): string => {
        if (subsectionShoulders && !subsectionShoulders.issue) {
            const layout = encodeMoundLayout(draft, displayedMounds) + subsections.map(({ id, edge, grade }) =>
                encodeAdditionalSubsection(edge, grade, subsectionMounds[id] ?? [])).join("");
            const sections = subsectionShoulders.sections.map(part => part!.changes.map(({ x, z, edge, region, units }) =>
                [x, z, edge, region, units].join(",")).join(";"));
            return [layout, "shoulder-subsections", ...sections].join("\n");
        }
        if (connectedOutward) {
            return draft;
        }
        if ((interiorConstruction || mixedShoulder || fittedIndependent) && earthwork) {
            const rows = earthwork.changes.map(({ x, z, edge, region, units }) => [x, z, edge, region, units].join(","));
            const method = fittedIndependent ? "independent-shoulders" : mixedShoulder ? "mixed-shoulder" : "interior";
            return [encodeMoundLayout(draft, displayedMounds), method, ...rows].join("\n");
        }
        const topsoil = earthwork?.topsoil.length
            ? "#" + earthwork.topsoil.map(({ location, volume }) => `${location},${volume}`).join(";") : "";
        const cornerFinish = encodeCornerFinish(finish);
        if (mixedConstruction && earthwork && sharedReceiver?.length) {
            const donor = donorEdges[0].index;
            const encoded = encodeChoices(signature, { ...choices, [donor]: { ...choices[donor], inwardLayout: "central" } }, outline.length);
            const withReceiver = encodeMoundLayout(encoded, { [donor]: sharedReceiver });
            const totals = [Math.round(earthwork.cut / earthwork.unitVolume), Math.round(earthwork.shoulderFill / earthwork.unitVolume)];
            const rows = earthwork.changes.map(({ x, z, region, units, edge }) => [x, z, region, units, edge].join(","));
            return [withReceiver + topsoil + cornerFinish, totals.join(","), ...rows].join("\n");
        }
        return encodeMoundLayout(draft, displayedMounds) + subsections.map(({ id, edge, grade }) =>
            encodeAdditionalSubsection(edge, grade, subsectionMounds[id] ?? [])).join("") + topsoil + cornerFinish;
    };
    const approveDraft = () => setSaveId(save(draftPacket()));
    const soilResult = useValue(soilPreviewBinding);
    const [quoteRequest, setQuoteRequest] = useState<{packet: string; id: number; site: string}>();
    const [retryQuote, setRetryQuote] = useState(0);
    const needsSoil = !!previewSite && !automaticDefault && !readOnlyPreview && !physicalPreview && !editorEarthwork &&
        changedEdges.some(c => c.treatment === "outward" || c.treatment === "hybrid");
    const readyForQuote = needsSoil && !choiceFailure && !approvalPending && !fittingShoulder && !saving && !approved && surveyProgress <= 0;
    const packet = useMemo(() => readyForQuote ? draftPacket() : "",
        [readyForQuote, draft, earthwork, measuredSubsections, connectedOutward, fittedIndependent, displayedMounds, gradingMinimums, sharedReceiver, subsections, subsectionMounds]);
    useEffect(() => {
        setQuoteRequest(undefined);
        if (!packet || !previewSite) return;
        const delay = window.setTimeout(() => {
            const id = ++nextSoilRequest;
            setQuoteRequest({ packet, id, site: previewSite });
            trigger("landfillLifecycle", "previewGradingSoil", previewSite, packet, id);
        }, 350);
        return () => window.clearTimeout(delay);
    }, [packet, previewSite, retryQuote]);
    const [responseId, lines, issue]: [number, [number, number][] | null, string?] = JSON.parse(soilResult || "[0,null]");
    const quoted = quoteRequest && quoteRequest.packet === packet && quoteRequest.site === previewSite &&
        quoteRequest.id === responseId ? lines : undefined;
    const [expiredId,setExpiredId] = useState<number>();
    useEffect(()=>{
        if(!quoteRequest || quoted!==undefined) return;
        const timer=window.setTimeout(()=>setExpiredId(quoteRequest.id),15000);
        return ()=>window.clearTimeout(timer);
    },[quoteRequest,quoted]);
    const expired = !!quoteRequest && expiredId===quoteRequest.id && quoted===undefined;
    const fitBlock = !needsSoil || saving || approved || quoted != null ? "" :
        expired ? "Terrain check timed out. Retry the soil estimate." :
        quoted === null ? issue || "Terrain fit could not be verified. Retry or change the plan." : "Checking terrain and corner fit before saving...";
    const soilQuote = !!packet && <div className={styles.muted} aria-live="polite">
        {quoted === undefined && !expired ? "Calculating soil including corners..." :
            quoted == null ? <ActionButton onClick={() => setRetryQuote(r => r + 1)}>Retry soil estimate</ActionButton> : <>
                <p>Imported topsoil including corners and end transitions</p>
                {quoted.map(([location, volume]) => <p key={location}>{`${location > 0 ? "Edge" : "Corner"} ${Math.abs(location)} - ${volume.toFixed(3)} cubic m`}</p>)}
                <p>{`Plan total - ${quoted.reduce((sum, line) => sum + line[1], 0).toFixed(3)} cubic m`}</p>
            </>}
    </div>;
    const editSubsection = (id?: number) => {
        setInspectKey(undefined);
        setAdjustment("");
        setFitFeedback("");
        setShoulderPicker(undefined);
        setActiveSubsectionId(id);
    };
    const applyClearSubsections = (grade: EdgeChoice, sections: readonly EdgeSection[], edge = edgeIndex, replacePlan = false) => {
        if (!physicalPreview && (grade.treatment === "outward" || grade.treatment === "hybrid")) {
            const count = sectionCount(edges[edge]);
            sections = sections.flatMap(([start, end]) => {
                const { low, high } = boundsFor(edges[edge], grade);
                const a = Math.max(low, start);
                const b = Math.min(high, end);
                return a < b ? [[a, b] as EdgeSection] : [];
            });
        }
        if (!sections.length) return;
        const [longest, ...remaining] = sections;
        const previousGrade = choices[edge];
        const layout = previousGrade?.treatment === grade.treatment && previousGrade.ratio === grade.ratio &&
            previousGrade.section?.[0] === longest[0] && previousGrade.section?.[1] === longest[1] ? previousGrade.inwardLayout : undefined;
        setSelectedDefault(false);
        setChoiceMade(true);
        setReviewedSubsections(previous => replacePlan ? new Set() :
            new Set([...previous].filter(key => !key.startsWith(`${edge}:`))));
        setChoices(previous => ({ ...(replacePlan ? {} : previous), [edge]: { ...grade, section: longest, inwardLayout: layout } }));
        const added = remaining.map(section => ({ id: ++nextSubsectionId.current, edge,
            grade: { ...grade, section, inwardLayout: undefined } }));
        setSubsections(previous => [...(replacePlan ? [] : previous.filter(entry => entry.edge !== edge)), ...added]);
        selectEdge(edge);
    };
    const useRecommended = () => {
        setSelectedDefault(true);
        setChoiceMade(true);
        setFitFeedback("");
        setSubsections([]);
        setReviewedSubsections(new Set());
        setChoices(recommended);
        setCollapsedGroups(new Set(recommendedEdges.flatMap(({ index }) => [`${index}:treatment`, `${index}:slope`])));
        selectEdge(recommendedEdges[0]?.index ?? edgeIndex);
    };
    useEffect(() => {
        if (!automaticDefault || readOnlyPreview || !signature || surveyProgress > 0 || saving || !recommendation || approvalPending) return;
        if (approved) {
            if (screening.limited && !extendedSearch) onSearchLimit?.();
            reportDefault?.(changedEdges.length
                ? "Recommended plan selected."
                : "No new grade passed all checks. The existing grade was saved for confirmation.", true);
            cancel();
            return;
        }
        const key = encodeChoices("", recommended, outline.length);
        const next = () => {
            if (!recommendedEdges.length) {
                reportDefault?.(saveFeedback || approveReason || "The existing grade could not be saved. Conduct a fresh plat survey.");
                cancel();
                return;
            }
            setLastRejected(saveProgress === -1 ? saveFeedback : approveReason);
            trigger("landfillLifecycle","gradeTrace",("rejected "+(saveProgress===-1?saveFeedback:approveReason)).slice(0,275));
            autoRunning.current = false;
            setSaveId(0);
            // Native terrain includes fence footings beyond the preview samples.
            // Refit the affected end, preserving other edges and grouped curves.
            const conflict = saveProgress === -1 && saveFeedback.match(/Edge (\d+) overlaps another grading section on the native terrain grid/i);
            let retryPlan: DefaultGradePlan | undefined;
            if (conflict && rejectedDefaults.size < 10) {
                const index = Number(conflict[1])-1;
                if (recommended[index] && !curves.has(index) && recommendedEdges.length > 1) {
                    const candidate = {...originalRecommendation};
                    const trim = saveFeedback.match(/Shorten the (start|end) by (\d+) survey intervals/i);
                    const bank = edges[index];
                    const n = sectionCount(bank);
                    const [a,b] = candidate[index].section ?? [0,n];
                    const steps = trim ? Number(trim[2]) : 0;
                    const lo = a + (trim?.[1]==="start" ? steps : 0);
                    const hi = b - (trim?.[1]==="end" ? steps : 0);
                    if(steps>0 && rejectedDefaults.size<8 && (hi-lo)*bank.length/n>=16)
                        candidate[index]={...candidate[index],section:[lo,hi]};
                    else delete candidate[index];
                    if (!rejectedDefaults.has(encodeChoices("", candidate, outline.length))) retryPlan = candidate;
                }
            }
            if(!retryPlan && Object.values(recommended).some(g=>g.inwardLayout==="uniform")) retryPlan=originalRecommendation;
            setReducedPlan(retryPlan);
            setRejectedDefaults(previous => new Map(previous).set(key, recommended));
        };
        if (appliedRecommendation.current !== key) {
            appliedRecommendation.current = key;
            useRecommended();
            return;
        }
        if (!measuredEarthwork && changedEdges.length > 0 && !connectedOutward) return;
        // Rollback invalidates the native survey for every layout on the site.
        if (saveProgress === -1 && /conduct a current plat survey/i.test(saveFeedback)) {
            reportDefault?.("The survey is out of date. Click Conduct plat survey, then Use recommended plan again.");
            cancel();
            return;
        }
        if (saveProgress === -1 && /timed out|try again|retry/i.test(saveFeedback)) return;
        if (saveProgress === -1 || approveReason) {
            next();
        } else if (!autoRunning.current) {
            autoRunning.current = true;
            approveDraft();
        }
    });
    const validationJob = subsections.length ? subsectionsJob : earthworkJob;
    const retrySave = saveProgress === -1 && /timed out|try again|retry/i.test(saveFeedback);
    const recommendationError = recommendationJob.error || validationJob.error || moundJob.error ||
        (retrySave && saveFeedback) || "";
    const retrySaveCheck = useCallback(() => {
        setSaveId(0);
        autoRunning.current = false;
    }, []);
    const retryRecommendation = recommendationJob.error ? recommendationJob.retry : validationJob.error ? validationJob.retry :
        moundJob.error ? moundJob.retry : retrySaveCheck;
    useEffect(() => {
        if (!automaticDefault || !reportDefaultStatus) return;
        reportDefaultStatus({
            ruledOut: rejectedDefaults.size,
            error: recommendationError,
            retry: recommendationError ? retryRecommendation : undefined,
            saving,
            lastRejected
        });
    }, [automaticDefault, reportDefaultStatus, rejectedDefaults.size, recommendationError, retryRecommendation, saving, lastRejected]);
    const blockerSummary = (list: readonly PlatFeature[]) => [...new Set(list.map(platFeatureName))].slice(0, 3).join(", ");
    const optionInspection = (option: { key: string; candidate?: EdgeChoice }, tooltip?: string) => {
        if (!unavailableOptions.some(item => item.key === option.key)) return { tooltip };
        return { tooltip: tooltip ? `${tooltip} Click to inspect.` : unavailableTooltip, expanded: inspectKey === option.key,
            onLockedClick: () => setInspectKey(previous => previous === option.key ? undefined : option.key) };
    };
    const planProps = { outline, edges, zones, selected, bounds: displayBounds, receivers: screen.receivers, recordedReceiver, selectEdge,
        finish, gaps: subsectionGaps,
        constraints: hideConstraints ? undefined : constraints, blockedPath: hideConstraints || inspection ? "" : blockedPath, conflictPath };
    const heading = view === "obstacles" ? "Detailed obstacle map" :
        view === "conversion" ? "Pre-capping conversion preview" : "Pre-capping grading draft";
    if (automaticDefault) return null;
    return createPortal(<div className={styles.overlay} onMouseDown={event => event.stopPropagation()}>
        <section ref={dialog} aria-hidden={comparison ? true : undefined} className={styles.dialog} role="dialog" aria-modal="true" aria-label={heading} tabIndex={-1}
            onKeyDown={event => {
                if (event.key === "Escape") {
                    event.stopPropagation();
                    if (view !== "grading") setView("grading");
                    else if (inspection) setInspectKey(undefined);
                    else if (!saving) cancel();
                }
                if (event.key !== "Tab") return;
                const buttons = dialog.current?.querySelectorAll<HTMLElement>("button:not([disabled]), [tabindex='0']");
                if (!buttons?.length) return;
                const first = buttons[0], last = buttons[buttons.length - 1];
                const active = document.activeElement;
                if (event.shiftKey && (active === first || active === dialog.current)) { event.preventDefault(); last.focus(); }
                if (!event.shiftKey && active === last) { event.preventDefault(); first.focus(); }
            }}>
            {view === "obstacles" && features ? <>
                <header className={styles.header}><h2>Detailed obstacle map</h2>
                    <ActionButton onClick={() => setView("grading")}>Back to grading draft</ActionButton>
                </header>
                <div className={styles.body} data-landfill-scroll=""><ObstacleMap features={features} surveyedBounds={surveyedBounds} terrainStep={survey.profiles?.terrain?.[3]?.step}
                    outline={outline} edge={selected} zones={zones} conflictPath={conflictPath} conflictNames={conflictNames} /></div>
            </> : view === "conversion" && conversion ? <>
                <header className={styles.header}><h2>Pre-capping conversion preview</h2>
                    <ActionButton onClick={() => setView("grading")}>Back to grading draft</ActionButton>
                </header>
                <div className={`${styles.body} ${styles.conversionLayout}`} data-landfill-scroll="">
                    <div className={styles.conversionOptions}>
                        <p>{areaNote + " | Receiving areas " + screen.receivers.length + " | Mapped constraints " + (features?.length ?? 0)}</p>
                        <p>{"Graded edges " + changedEdges.length + ". " + (overlapText || "Template eligibility still needs the finished cap and access checks.")}</p>
                        <ConversionGallery workflow={conversion} previewOnly previewArea={conversionArea} previewAssessments={assessments} />
                    </div>
                    <AfterUse screen={screen} zones={zones} hasRecordedReceiver={!!recordedReceiver} />
                </div>
            </> : <><header className={styles.header}>
                {lateOutward ? <div><h2>Outward regrading study</h2><p>As-is and Outward edges only. Preview changes without disturbing the cap.</p></div> :
                <div><h2>Grading plan</h2><p>Choose an edge to edit its slope. Save here, then confirm in Pre-capping.</p></div>}
                <div className={styles.footerActions}>
                    {fittingShoulder && <ActionButton onClick={cancelShoulderFit}>Cancel subsection search</ActionButton>}
                    <LandfillHelp grading />
                {conversion && <ActionButton disabled={saving} onClick={() => setView("conversion")}>Conversion preview</ActionButton>}
                    <ActionButton label="Cancel grading draft" disabled={saving} onClick={cancel}>Cancel</ActionButton>
                </div>
            </header>
            {overlapText && <div role="alert" style={{backgroundColor:"#872e2a",color:"white",padding:"6px 12px"}}>{overlapText}</div>}
            <div className={styles.body} style={needsConsent ? {maxHeight:"calc(100vh - 268px)"} : undefined} data-landfill-scroll="">
                <div className={styles.layout} data-consent={needsConsent ? "yes" : "no"}>
                    <section className={styles.controls} data-landfill-scroll="" aria-label="Edge grading choices">
                        <h3>Choose an edge</h3>
                        {fittingShoulder && <ProgressGauge label="Finding a buildable subsection" detail={fitFeedback} />}
                        <nav className={styles.edgePicker} aria-label="Survey outline edges">
                            {Array.from({ length: Math.ceil(picker.length / 5) }, (_, row) =>
                                <div className={styles.edgeRow} key={row}>
                                    {picker.slice(row * 5, row * 5 + 5).map(edge =>
                                        <ActionButton key={edge.index} disabled={!editableEdge(edge.index)} toggle={edge.index === selected.index}
                                            className={`${styles.edgeButton} ${curves.has(edge.index)?styles.curveButton:""} ${edgeClasses[choices[edge.index]?.treatment ?? "keep"]}`} label={curves.has(edge.index) ? `Edges ${edge.index+1}–${curves.get(edge.index)!.last+1}` : `Edge ${edge.index + 1}`}
                                            tooltip={`Edge ${edge.index + 1} · ${Math.round(edge.length)} m · ${treatments.find(t => t.id === choices[edge.index]?.treatment)?.label ?? "Keep the edge"}`}
                                            onClick={() => selectEdge(edge.index)}>{curves.has(edge.index) ? <span>{`Edges ${edge.index+1}–${curves.get(edge.index)!.last+1}`}</span> : edge.index + 1}</ActionButton>)}
                                </div>)}
                        </nav>
                        {arc ? <><h3>{`Edges ${arc.first+1}–${arc.last+1}`}</h3>
                            <p>{`Curved section, ${Math.round(arc.length)} m`}</p>
                            <p>One continuous slope follows the bend. Its waste goes to one shared destination.</p>
                            <ActionButton toggle={choice.treatment==="keep"} onClick={()=>update({...defaultChoice,ratio:undefined,inwardLayout:undefined,section:undefined})}>Keep curve as-is</ActionButton>
                            {[2,3,4,5,6,7,8,9,10].map(ratio=><ActionButton key={ratio}
                                toggle={choice.treatment==="inward" && choice.ratio===ratio}
                                tooltip="Check this slope over the complete curve and fit its waste at a central mound."
                                onClick={()=>update({treatment:"inward",ratio,receiver:"interior",section:undefined,inwardLayout:"central"})}>
                                {`Inward 1:${ratio} (${+(100/ratio).toFixed(1)}%)`}</ActionButton>)}
                            {choice.treatment==="inward" && <p>{`Waste relocation - ${choice.inwardLayout==="uniform"?"uniform spread layer":choice.inwardLayout==="central"?"central mound":choice.inwardLayout==="plateau"?"flat pad":choice.inwardLayout+" mounds"}`}</p>}</> : <>
                        <h3>{`Edge ${selected.index + 1} · ${Math.round(selected.length)} m`}</h3>
                        <PreviewJobStatus label={`Checking options for Edge ${selected.index + 1}`} job={optionsJob} />
                        {showSubsectionPlanner && <section className={styles.subsectionPlanner} aria-label="Edge subsections">
                            <h4>Subsections to review</h4>
                            <div className={styles.subsectionChoices}>
                                {primarySection && <ActionButton toggle={!activeSubsection}
                                    appearance={subsectionReview?.ready.has(`${edgeIndex}:0`) ? reviewedSubsectionStyle : undefined}
                                    tooltip="Edit the first subsection on this edge." onClick={() => editSubsection()}>
                                    <span>{sectionLabel(selected, primarySection)}</span>
                                    <small>{subsectionReview?.status[`${edgeIndex}:0`]}</small>
                                </ActionButton>}
                                {subsectionDrafts.map(({ id, grade }) => grade.section && <ActionButton key={id}
                                    appearance={subsectionReview?.ready.has(`${edgeIndex}:${id}`) ? reviewedSubsectionStyle : undefined}
                                    toggle={activeSubsection?.id === id} tooltip="Edit this subsection independently."
                                    onClick={() => editSubsection(id)}>
                                    <span>{sectionLabel(selected, grade.section)}</span>
                                    <small>{subsectionReview?.status[`${edgeIndex}:${id}`]}</small>
                                </ActionButton>)}
                            </div>
                            {subsectionGaps.filter(gap => gap.edge === edgeIndex).map(gap =>
                                <p className={styles.muted} key={gap.range[0]}>
                                    {`${sectionLabel(selected, gap.range)} · Keep existing grade and surface · ${gap.obstacles.join(", ") || "Unchanged subsection"} · ${gap.fence.length ? "Fence detour fits" : "No clear fence detour"}.`}
                                </p>)}
                            {subsectionReview?.totals && <p className={styles.muted} aria-live="polite">
                                {`Estimated for this edge · waste cut ${Math.round(subsectionReview.totals.cut)} m³ · waste fill needed in shoulders ${Math.round(subsectionReview.totals.wasteFill)} m³.`}
                            </p>}
                        </section>}
                        <ChoiceHeading title="Edge type" value={treatments.find(t => t.id === choice.treatment)?.label}
                            open={groupOpen("treatment")} disabled={saving} onToggle={() => toggleGroup("treatment")} />
                        {facilityFrontage && <p className={styles.muted}>This edge serves the main landfill building or its access.</p>}
                        {physicalPreview && <p className={styles.warning}>{editorEarthwork
                            ? "This physical trial uses one inward edge and one section per shoulder. The map can also show multiple clear subsections and the fence between them."
                            : "Build support in this preview is limited to one inward edge with fitted mounds. Outward and Hybrid diagrams still show the available space and survey conflicts."}
                        </p>}
                        {groupOpen("treatment") && <div className={styles.treatments}>
                            {[0, 2, 4].map(start => <div className={styles.treatmentRow} key={start}>
                                {optionScreen.treatments.slice(start, start + 2).filter(option=>!lateOutward || ["keep","outward"].includes(option.id)).map(option => {
                                    const requiresSurvey = needsPlatSurvey && (option.id === "inward" || option.id === "hybrid");
                                    const keepBlocked = option.id === "keep" && (activeSubsection || subsectionDrafts.length > 0);
                                    const tooltip = keepBlocked ? "Remove the added subsection to leave that stretch unchanged."
                                        : requiresSurvey ? "Conduct a plat survey to measure cut and check waste destinations."
                                        : option.blockedBy.length ? blockerSummary(option.blockedBy)
                                        : "reason" in option && option.reason ? option.reason : treatments.find(t => t.id === option.id)?.detail;
                                    return <ActionButton key={option.id} toggle={choice.treatment === option.id}
                                        disabled={saving || requiresSurvey || !!keepBlocked} locked={!option.candidate}
                                        className={styles.treatment}
                                        appearance={!option.candidate && "reason" in option && isReceivingIssue(option.reason)
                                            ? receivingConflictStyle : undefined}
                                        {...optionInspection(option, tooltip)}
                                        onClick={() => {
                                            chooseTreatment(option);
                                            setGroupOpen("treatment", false, ["slope", "section", "singleMound", "dispersedMounds"]);
                                        }}><span className={styles.compareRadio}/><span>{option.label}</span></ActionButton>;
                                })}
                                {facilityFrontage && start === 2 && <ActionButton locked ariaDisabled className={styles.treatment} onClick={() => undefined}
                                    tooltip="Facility maintenance entrances are planned for a later version.">
                                    Facility maintenance entrance
                                </ActionButton>}
                            </div>)}
                        </div>}
                        {groupOpen("treatment") && optionResult?.inwardUnavailableReason &&
                            <p className={styles.warning} style={{ width: "100%", whiteSpace: "normal" }}>Inward slope unavailable. {optionResult.inwardUnavailableReason}</p>}
                        <p className={styles.muted}>{treatments.find(t => t.id === choice.treatment)?.detail}</p>
                        {inspection && !("ratio" in inspection) && "reason" in inspection && isReceivingIssue(inspection.reason) &&
                            <p className={styles.receivingError} role="alert">{inspection.reason}</p>}
                        {adjustment && <p className={styles.warning} role="status">{adjustment}</p>}
                        {choice.treatment !== "keep" && choice.treatment !== "wall" && <>
                            <ChoiceHeading title="Slope" value={choice.ratio ? gradeLabel(choice.ratio) : undefined} headingRef={slopeHeading}
                                open={groupOpen("slope")} disabled={saving} onToggle={() => toggleGroup("slope")} />
                            {groupOpen("slope") && choice.treatment === "outward" && !facilityFrontage && <section>
                                <ActionButton disabled={saving || fittingShoulder || optionsJob.pending || !fittedAdaptive}
                                    onClick={()=>{
                                        if(!fittedAdaptive?.candidate) return;
                                        setInspectKey(undefined);
                                        setGroupOpen("slope", false, ["section"]);
                                        void fitShoulderSubsection(fittedAdaptive.candidate);
                                    }}>
                                    Adaptive · {optionsJob.pending ? "Checking space…" : fittedAdaptive ? "Use "+gradeLabel(fittedAdaptive.ratio) : "No clear fit"}
                                </ActionButton>
                                <p className={styles.muted}>Picks a slope from the survey, then checks the longest stretch that fits the terrain and fence. Saves one slope per span.</p>
                            {choice.treatment === "outward" && !facilityFrontage && <AdaptiveOutwardPreview key={selected.index}
                                edge={selected} profiles={survey.profiles} features={features} bounds={surveyedBounds}/>}
                            </section>}
                            {groupOpen("slope") && <div className={styles.slopes} aria-label="Slope ratios">
                                {optionScreen.slopes.filter(o=>o.ratio!==2 || !!o.candidate).map(option => {
                                    const run = slopeRuns.get(option.ratio);
                                    return <ActionButton key={option.ratio}
                                    toggle={choice.ratio === option.ratio} disabled={saving || fittingShoulder || surveyProgress > 0} locked={!option.candidate}
                                    appearance={!option.candidate && isReceivingIssue(option.reason) ? receivingConflictStyle : undefined}
                                    {...optionInspection(option, [option.reason || (option.conflicts.length ?
                                        `Conflicts with ${blockerSummary(option.conflicts)}.` :
                                        `1 m vertical rise per ${option.ratio} m horizontally.`),
                                        run ? `Slope needs ${describeSlopeRun(run)} at the tallest surveyed station.` : ""].filter(Boolean).join(" "))}
                                    onClick={() => selectSlope(option)}><span className={styles.compareRadio}/><span>{option.label}</span></ActionButton>;
                                })}
                            </div>}
                            {inspection && "ratio" in inspection && isReceivingIssue(inspection.reason) &&
                                <p className={styles.receivingError} role="alert">{inspection.reason}</p>}
                            {mixedConstruction && sharedReceiver?.length ? <p className={styles.muted}>
                                The remaining waste goes to a central mound inside the landfill.
                            </p> : null}
                            {choice.ratio && gradingMinimums.distances.slopes.length > 0 && <section className={styles.muted}>
                              <Dropdown key={`${selected.index}:${choice.treatment}`}
                                label="Slope details and minimum distances" defaultOpen={false}>
                                {gradingMinimums.distances.slopes.map(({ edge, start, end, run }) => <div key={edge.index}>
                                    <strong>{`Edge ${edge.index + 1}`}</strong>
                                    {(start !== undefined || end !== undefined) && <p>{`Corner reserves · ${distanceLabel(start ?? 0)} at the start / ${distanceLabel(end ?? 0)} at the end.`}</p>}
                                    <ul>{gradingMinimums.checks[edge.index].map(check =>
                                        <li key={check.label} className={distanceCheckFails(check) ? styles.warning : undefined}>
                                            {describeDistanceCheck(check)}
                                        </li>)}</ul>
                                    {gradingMinimums.notices[edge.index].map(notice => <p key={notice} className={styles.warning}>{notice}</p>)}
                                    {gradingMinimums.obstacles[edge.index].length > 0 && <p className={styles.warning}>
                                        {`Footprint conflicts: ${[...new Set(gradingMinimums.obstacles[edge.index].map(platFeatureName))].join(", ")}.`}
                                    </p>}
                                    {run.outerRun > 0 && <p>Near and outer waste destinations use the same shoulder footprint at this slope.</p>}
                                </div>)}
                                {planWaste && (!needsSoil || changedEdges.some(g => g.treatment !== "outward")) && <p>{`${earthwork ? "Sampled waste and shoulder volumes" : "Edge-body estimate"} · ${Math.round(planWaste.cut)} m³ cut / ${Math.round(planWaste.shoulderFill)} m³ fill.`}
                                    {!earthwork?.topsoilTotal && (planWaste.shortfall >= .5 ? ` Estimated fill shortfall: ${Math.round(planWaste.shortfall)} m³.`
                                        : earthwork && planWaste.surplus >= .5 ? ` Waste left to place: ${Math.round(planWaste.surplus)} m³.` : "")}
                                    {earthwork ? (earthwork.byCorner.some(corner => corner.purpose === "earthwork")
                                        ? ` Inward and hybrid corner joins account for ${Math.round(earthwork.corner.cut)} m³ cut and ${Math.round(earthwork.corner.shoulderFill)} m³ fill.`
                                        : " Outward corner transitions are included in shoulder fill.")
                                        : " Shared-corner waste still needs a combined calculation."}
                                </p>}
                                {!needsSoil && !!earthwork?.topsoil.length && <p>
                                    {earthwork.topsoil.map(({ location, volume }) =>
                                        `${location > 0 ? "Edge" : "Corner"} ${Math.abs(location)}: ${Math.round(volume).toLocaleString()} m³`).join(" · ")}
                                    {` · Imported grading topsoil: ${Math.round(earthwork.topsoilTotal).toLocaleString()} m³ (estimate)`}
                                </p>}
                                {earthwork?.blockers.length ? <p className={styles.warning}>
                                    {`Combined grading footprint conflicts: ${earthwork.blockers.join(", ")}.`}
                                </p> : null}
                                {earthwork && earthwork.pendingNodes.length > 0 && <p>
                                    Corner transitions still need verification before construction.
                                </p>}
                                {Object.values(gradingMinimums.corners.purposes).includes("transition") && <p>
                                    Outward and as-is joins check the transition only. Any fill is part of the adjoining shoulder.
                                    These joins have no separate waste move.
                                </p>}
                                {gradingMinimums.exteriorTransitions.filter(join => join.edges.includes(selected.index)).map(join => <p key={join.node}>
                                    {join.status === "full"
                                        ? `Corner ${join.node + 1} has room for the full outward transition.`
                                        : join.status === "shortened"
                                            ? `Corner ${join.node + 1} can use a shorter transition. Run on each side: ${join.runs.map(distanceLabel).join(" / ")}.`
                                            : join.fence.length > 0
                                                ? `Keep Corner ${join.node + 1} steep. Connect the shoulder fences through the original landfill node.`
                                                : `Corner ${join.node + 1} has no clear replacement fence route through its landfill area node.`}
                                    {join.obstacles.length ? ` Limited by ${join.obstacles.join(", ")}.` : ""}
                                    {join.needsDifferentSections ? " The slopes end too soon to connect."
                                        : join.status === "shortened" ? ` Allow ${join.tieIns.filter(tie => tie.required > 0)
                                            .map(tie => distanceLabel(tie.required)).join(" / ")} along the edges to connect the slopes.` : ""}
                                </p>)}
                                {earthwork?.hybridCorners.filter(corner =>
                                    gradingMinimums.exteriorTransitions.find(join => join.node === corner.node)?.edges.includes(selected.index))
                                    .map(corner => <p key={corner.node}>
                                        {`Corner ${corner.node + 1} · ${Math.round(corner.cut)} m³ of waste cut · ${Math.round(corner.outward)} m³ placed outside · ${Math.round(corner.inward)} m³ for interior placement.`}
                                        {corner.finish === "as-is" && " Keep the exterior corner steep."}
                                        {corner.outward > 0 && corner.outward + .01 < corner.required && " Available waste limits the depth of the exterior blend."}
                                    </p>)}
                                {gradingMinimums.distances.slopes.length > 1 && wasteForInterior >= .5 && <>
                                    <ChoiceHeading title="Space for combined leftover waste" subgroup open={showReceivingDistances}
                                        onToggle={() => setShowReceivingDistances(show => !show)} />
                                    {planReceivingReview && <>
                                        <p>{`Estimate for ${Math.round(wasteForInterior)} m³ after shoulder fill, using Edge ${planReceivingReview.edge + 1} as the reference for mound placement.`}</p>
                                        <DestinationMinimums dimensions={planReceivingReview.dimensions} layouts={planReceivingReview.layouts} />
                                    </>}
                                </>}
                              </Dropdown>
                            </section>}
                            {!fittingShoulder && fitFailed && <p className={styles.receivingError} role="alert">{fitFeedback}</p>}
                            {choice.treatment === "inward" && choice.ratio && !choice.section &&
                                <p className={styles.muted}>Inward slopes use the entire edge and both corners.</p>}
                            {choice.treatment === "inward" && choice.section &&
                                <p className={styles.muted}>Inward slope fitted to {sectionLabel(selected,choice.section)}. The remaining ends stay as-is.</p>}
                            {(canTrimInside || canTrimShoulder || !optionScreen.wholeEdgeBuildable && (choice.section || optionScreen.sections.length > 0)) && <>
                                <ChoiceHeading title={missingShoulders.includes(selected.index + 1) ? "Unverified subsection" : "Buildable subsection"} help={subsectionHelp}
                                    value={choice.section ? sectionLabel(selected, choice.section, canTrimShoulder) : undefined}
                                    open={groupOpen("section")} disabled={saving} onToggle={() => toggleGroup("section")} />
                                {groupOpen("section") && <>
                                    {canTrimShoulder &&
                                        <ActionButton disabled={saving || fittingShoulder} onClick={() => void fitShoulderSubsection(choice, true, true)}
                                            tooltip="Fit the longest clear stretch using both neighboring grades and the replacement fence.">
                                            {fittingShoulder ? "Checking surveyed stretches…" : fitFailed ? "Retry subsection search" : "Find a buildable subsection"}
                                        </ActionButton>}
                                    {!fittingShoulder && !fitFailed && fitFeedback && <p className={styles.muted} role="status">{fitFeedback}</p>}
                                    {choice.treatment!=="inward" && <p className={styles.muted}>{`Measured shoulder setbacks: ${measuredEnds.start.toFixed(1)} m at start, ${measuredEnds.end.toFixed(1)} m at end. Other constraints can shorten the section.`}</p>}
                                    <div className={styles.extentChoices} data-landfill-scroll="">
                                    {optionScreen.sections.length > 1 && <p className={styles.muted}>Surveyed stretches</p>}
                                    {(!canTrimShoulder || optionScreen.sections.length > 1) && optionScreen.sections.map(section => <ActionButton key={section.join("-")} disabled={saving}
                                        toggle={section[0] === choice.section?.[0] && section[1] === choice.section?.[1]}
                                        tooltip="Grade this stretch measured from the first corner of the edge."
                                        onClick={() => {
                                            const changed = section[0] !== choice.section?.[0] || section[1] !== choice.section?.[1];
                                            if (changed) {
                                                setAdjustment("");
                                                update({ section, inwardLayout: undefined });
                                            } else markSubsectionReviewed();
                                            setGroupOpen("section", false, changed ? ["singleMound", "dispersedMounds"] : []);
                                        }}>{sectionLabel(selected, section)}</ActionButton>)}
                                    </div>
                                </>}
                            </>}
                            {(canTrimInside || canTrimShoulder) && groupOpen("section") && <section className={styles.gradeEditorSection} aria-label="Adjust start and end">
                                <h4>Adjust start and end</h4>
                                <p className={styles.muted}>Distances are measured from the first node along this edge.</p>
                                <div className={styles.endpointButtons}>
                                    <ActionButton label="Subsection start" disabled={saving || fittingShoulder} expanded={shoulderPicker === "start"}
                                        tooltip="Distance from the edge’s first landfill area node to the start of the slope."
                                        onClick={() => setShoulderPicker(value => value === "start" ? undefined : "start")}>
                                        { "Start · " + shoulderDistance(shoulderSectionToEdit[0]) }
                                    </ActionButton>
                                    <ActionButton label="Subsection end" disabled={saving || fittingShoulder} expanded={shoulderPicker === "end"}
                                        tooltip="Distance from the edge’s first landfill area node to the end of the slope."
                                        onClick={() => setShoulderPicker(value => value === "end" ? undefined : "end")}>
                                        { "End · " + shoulderDistance(shoulderSectionToEdit[1]) }
                                    </ActionButton>
                                </div>
                                {shoulderPicker && <div className={styles.shoulderStations} data-landfill-scroll="">
                                    {shoulderStations.map(station => <ActionButton key={station}
                                        label={`Set subsection ${shoulderPicker} to ${shoulderDistance(station)}`} disabled={saving}
                                        toggle={station === shoulderSectionToEdit[shoulderPicker === "start" ? 0 : 1]}
                                        onClick={() => {
                                            const [start, end] = shoulderSectionToEdit;
                                            const section: EdgeSection = shoulderPicker === "start" ? [station, end] : [start, station];
                                            update(section[0] === start && section[1] === end ? { section } : { section, inwardLayout: undefined });
                                            setShoulderPicker(undefined);
                                        }}>{shoulderDistance(station)}</ActionButton>)}
                                </div>}
                            </section>}
                            {balance && !balance.measured && <p className={styles.muted}>
                                Conduct a plat survey to estimate volumes from terrain within the surveyed grading limits.
                            </p>}
                            {(receiverVolume ?? 0) >= .5 && <section ref={relocation} className={styles.gradeEditorSection} aria-label="Waste relocation"
                                style={highlightMounds ? incompleteApprovalStyle : undefined}>
                                <h4>Waste relocation</h4>

                                {compareButton(receivingReview?.conflict)}
                                {highlightMounds && !!inwardOptions?.size && <strong role="alert">Choose where to move the waste before saving.</strong>}
                                {!noDestination && <p aria-live="polite">{`${Math.round(receiverVolume!).toLocaleString()} cubic m to place inside the landfill.`}</p>}
                                {!physicalPreview && !editorEarthwork && !subsections.length && !noDestination &&
                                    <ActionButton toggle={choice.inwardLayout==="uniform"} disabled={saving}
                                        tooltip="Fill low ground first, then spread waste to one level across the available interior. Save checks slope clearance and capacity."
                                        onClick={()=>update({inwardLayout:"uniform",sharedCentral:false,spacing:undefined})}>
                                        <span className={styles.compareRadio}/>Uniform spread layer</ActionButton>}
                                {choice.inwardLayout==="uniform" && <p>One shared level top with gentle sides. The layer fits around other mounds and stops inside the graded banks. Exact capacity is checked on Save.</p>}
                                <PreviewJobStatus label="Checking waste relocation options" job={receivingJob} />
                                {showReceivingDistances && <PreviewJobStatus label="Measuring receiving space" job={planReceivingJob} />}
                                {inwardOptions && (inwardOptions.size || multipleAvailable) ? [
                                    { title: "Single mound", multiple: false }, { title: "Multiple mounds", multiple: true },
                                ].map(({ title, multiple }) => {
                                    const layouts = [...(multiple ? receivingReview?.bySpacing.get(activeSpacing) ?? inwardOptions : inwardOptions)].filter(([layout, mounds]) => (mounds.length > 1) === multiple &&
                                        ((layout !== "plateau" && layout !== "widePad" && layout !== "oblongPad") || !physicalPreview && !editorEarthwork));
                                    const group = multiple ? "dispersedMounds" : "singleMound";
                                    const layoutChosen = layouts.find(([layout]) => choice.inwardLayout === layout);
                                    return (layouts.length > 0 || multiple && multipleAvailable) && <div className={styles.receivers} role="group" aria-label={title} key={title}
                                        style={highlightMounds ? { border: "3px solid #ff394a", backgroundColor: "#961029" } : undefined}>
                                        <ChoiceHeading title={title} value={layoutChosen && (choice.sharedCentral ? "Shared" : moundName(layoutChosen[0]))} subgroup
                                            open={groupOpen(group)} disabled={saving} onToggle={() => toggleGroup(group)} />
                                        {multiple && groupOpen(group) && <>
                                            <ActionButton expanded={spacingExpanded} tooltip="Automatic finds a fit. Spread out favors distant sites. Clustered keeps the mounds together. Choose a count to apply." onClick={()=>setSpacingExpanded(v=>!v)}>Spacing · {activeSpacing==="auto"?"Automatic":activeSpacing==="spread"?"Spread out":"Clustered"}</ActionButton>
                                            {spacingExpanded && <>
                                            {(["auto","spread","cluster"] as const).map(mode=>
                                                <ActionButton key={mode} disabled={saving || !receivingReview?.counts.get(mode)?.length} tooltip={(mode==="auto"?"Find a layout that fits. ":mode==="spread"?"Favor sites farther apart. ":"Keep equal mounds near each other. ")+(receivingReview?.counts.get(mode)?.length?"Available mound counts: "+receivingReview.counts.get(mode)!.join(", "):"No group fits this spacing with the current slopes and other mounds.")} toggle={activeSpacing===mode}
                                                    onClick={()=>setBrowseSpacing(mode)}>
                                                    <span className={styles.compareRadio}/><span>{mode==="auto"?"Automatic":mode==="spread"?"Spread out":"Clustered"}</span></ActionButton>)}
                                            <p>Choose spacing, then click a count to apply it. Only equal-size groups that fit are listed.</p></>}
                                        </>}
                                        {!multiple && groupOpen(group) && layouts.some(([k])=>k==="widePad" || k==="oblongPad") && <p>Wide and oblong pads use one level top with 1:6 sides. Size depends on space and waste volume. Save checks the terrain.</p>}
                                        {groupOpen(group) && layouts.filter(([layout])=>multiple || receivingReview?.layouts.has(layout)).map(([layout, mounds]) => <ActionButton key={layout}
                                            disabled={saving} toggle={!choice.sharedCentral && choice.inwardLayout === layout && !!selectedMounds && (!multiple || activeSpacing===(choice.spacing??"auto"))}
                                            tooltip={`Fits ${mounds.length === 1 ? "one mound" : `${mounds.length} separate mounds`} with a ${mounds[0].radius.toFixed(1)} m radius each.`}
                                            onClick={() => {
                                                if (layout!=="crest" && donors.length && !subsections.length && !automaticDefault &&
                                                    (interiorConstruction || fittedIndependent || shoulderClearsNodes)) {
                                                    setMergeReview(false);setCombineEdge(selected.index);setSharePrompt(layout);
                                                    return;
                                                }
                                                if (multiple) update({inwardLayout:layout,spacing:activeSpacing});
                                                else if (receivingReview?.layouts.has(layout)) update({ inwardLayout: layout });
                                                else if(layout==="central" || layout==="plateau"){setMergeShape(layout);setMergeReview(true);}
                                                setGroupOpen("singleMound",false);setGroupOpen("dispersedMounds",false);
                                            }}><span className={styles.compareRadio}/><span>{moundName(layout)}</span></ActionButton>)}
                                        {!multiple && layoutChosen && !mergeReview && <p className={styles.warning}>Mound shape, size and location can limit later uses. See Conversion preview.</p>}
                                    </div>;
                                }) : <p className={styles.warning}>{features ? (noDestination ? relocationMessage : "Checking destinations...") :
                                    "Conduct a plat survey to check where the remaining waste can fit."}</p>}

                                {!!donors.length && (receiverVolume??0)>=.5 && !subsections.length && <ActionButton disabled={saving}
                                    toggle={combineEdge===selected.index} onClick={()=>{setMergeReview(false);setCombineEdge(combineEdge===selected.index?undefined:selected.index);}}>
                                    {combineEdge===selected.index?"Hide combined layouts":"Combine waste with "+donors.map(e=>"Edge "+(e.index+1)).join(", ")}
                                </ActionButton>}
                                {combineEdge===selected.index && !mergeJob.pending && mergeJob.value?.size===0 && <p style={{whiteSpace:"normal"}}>No combined layout fits these slopes and this spacing. Try another spacing or keep the destinations separate.</p>}
                                <PreviewJobStatus label="Checking combined layouts" job={mergeJob} />
                                {combineEdge===selected.index && !!mergeJob.value?.size && !mergeJob.pending &&
                                            <div style={{whiteSpace:"normal",borderTop:"1px solid #998774",paddingTop:"6px"}}>
                                                <strong>{choice.sharedCentral ? "Shared waste placement" : "Combine waste (optional)"}</strong>
                                                <p>Edges {[...donors,selected].map(e=>e.index+1).sort((a,b)=>a-b).join(", ")}</p>
                                                <p>Choose a separate layout above to keep this edge independent. Combining refits all listed edges together. Groups split waste equally.</p>
                                                {Array.from(mergeJob.value.keys()).map(k=>
                                                    <ActionButton className={styles.sharedRow} key={k} disabled={saving || (choice.sharedCentral && choice.inwardLayout===k && (choice.spacing??"auto")===(combinedSpacing(k)??"auto"))}
                                                        toggle={mergeReview ? mergeShape===k : !!choice.sharedCentral && choice.inwardLayout===k && (choice.spacing??"auto")===(combinedSpacing(k)??"auto")}
                                                        onClick={()=>{setMergeShape(k);setMergeReview(true);}}>
                                                        <span className={styles.compareRadio}/><span>{moundName(k)+(typeof k==="number"?" / "+(combinedSpacing(k)==="spread"?"spread out":combinedSpacing(k)==="cluster"?"clustered":"automatic"):"")+" ("+Math.round(mergeJob.value!.get(k)![0].radius)+" m radius)"}</span>
                                                    </ActionButton>)}
                                                {mergeReview && <><p className={styles.warning}>Larger mounds or pads may limit future conversion. Replace the listed destinations with one shared layout ({mergeShape && moundName(mergeShape)})?</p>
                                                    <ActionButton disabled={saving || !mergeShape || !mergeJob.value.has(mergeShape)}
                                                        onClick={()=>{if(mergeShape && mergeJob.value?.has(mergeShape)){
                                                            setSelectedDefault(false);setChoiceMade(true);setChoices(combinedChoices(mergeShape));setCombineEdge(undefined);setMergeReview(false);setGroupOpen("dispersedMounds",false);
                                                            setGroupOpen("singleMound",false);
                                                        }}}>Confirm combined layout</ActionButton>
                                                    <ActionButton onClick={()=>{setMergeReview(false);setMergeShape(undefined);}}>Keep previous choice</ActionButton>
                                                </>}
                                            </div>}

                                {choice.inwardLayout && !selectedMounds && receivingReview && !receivingJob.pending && !planReceivingJob.pending && <p className={styles.warning}>
                                    The saved receiving layout no longer fits. Choose another option after reviewing the site.
                                </p>}
                                {(balance?.measured || measuredReceiving) && <section className={styles.muted}>
                                    <ChoiceHeading title="Space needed for each waste destination" subgroup
                                        open={showReceivingDistances} onToggle={() => setShowReceivingDistances(show => !show)} />
                                    {showReceivingDistances && <>
                                        <DestinationMinimums dimensions={receivingReview?.dimensions} layouts={inwardOptions} />
                                        <p>Widths include 4 m of clearance around each mound. The widest location alone may only fit one mound.</p>
                                    </>}
                                </section>}
                            </section>}
                            {balance?.measured && !needsSoil && <div className={styles.muted} aria-live="polite">
                                <p>{`Edge cut ${Math.round(balance.cut)} m³ · shoulder fill ${Math.round(balance.fill)} m³.`}</p>
                                {(receiverVolume ?? 0) < .5 && <p>
                                    {(receiverVolume ?? 0) <= -.5 ? `${Math.round(-receiverVolume!)} m³ of imported grading topsoil for the shoulder.` :
                                        balance.fill - balance.cut >= .5 ? `${Math.round(balance.fill - balance.cut)} m³ of imported grading topsoil for the shoulder.` :
                                        "The modeled cut and fill balance."}
                                </p>}
                            </div>}
                        </>}
                        {soilQuote}
                        {unavailableOptions.length > 0 && <div className={styles.edgeConstraintNotice}>
                            <span>Some configurations unavailable</span>
                            <FailureInfo reason={edgeConstraintHelp} label="About unavailable configurations" />
                        </div>}
                        </>}
                    </section>
                    <div className={styles.diagrams} data-landfill-scroll="">
                        {startRecommendation && <ActionButton disabled={saving || surveyProgress > 0}
                            tooltip="Returns to Pre-capping to check the site and save a recommendation. Unsaved edits will be discarded."
                            onClick={startRecommendation}>Use recommended plan</ActionButton>}
                        {slopeConflicts.length > 0 && <section className={styles.slopeConflict} role="alert">
                            <strong>Slopes overlap inside the landfill</strong>
                            {slopeConflicts.map(span => {
                                const describe = (i: number) => {
                                    const grade = i === edgeIndex ? choice : choices[i];
                                    return "Edge " + (i + 1) + " (" + (grade.treatment === "hybrid" ? "Hybrid" : "Inward") + " 1:" + grade.ratio + ")";
                                };
                                return <p key={span.edge + "-" + span.other}>{describe(span.edge)+" and "+describe(span.other)+" need "+distanceLabel(span.required)+" together. Only "+distanceLabel(span.available)+" fits at "+distanceLabel(span.station)+" along Edge "+(span.edge+1)+". Overlap is "+distanceLabel(span.required-span.available)+"."}</p>;
                            })}
                            Shorten a facing subsection or change one edge type. Moving mounds cannot separate the slopes.
                            <ActionButton onClick={() => {
                                setShowOverlap(true); setOverlapScenario(0); pickOption(0);
                                showComparison((relocationMessage && comparisons.get(relocationMessage)) || []);
                            }}>Compare slope overlap</ActionButton>
                        </section>}
                        {canExtend && <div>
                            <PreviewJobStatus label="Checking longer straight edges" job={straightJob} />
                            {!longer && straightJob.value && <p>The corners cannot extend farther at these slopes. This alone does not block saving.</p>}
                            {!lateOutward && longer && <ActionButton disabled={saving || surveyProgress > 0}
                                tooltip="Extend adjacent outward slopes toward their shared corner. Preserve the other endpoints and ratios."
                                onClick={() => setChoices(longer)}>Extend straight edges before corners</ActionButton>}
                            {longer && exteriorEdges.filter(e => choices[e.index] !== longer[e.index]).map(e =>
                                <p key={e.index}>Edge {e.index+1} · {sectionLabel(e,longer[e.index].section!)}</p>)}
                        </div>}
                        <div className={styles.mapPair}>
                            <PlanView {...planProps} />
                            <PlanView {...planProps} after />
                        </div>
                        <ActionButton className={styles.mapVisibility} disabled={!constraints || surveyProgress>0}
                            tooltip={!constraints ? "Conduct a plat survey first." : "Change obstacle visibility on both diagrams."}
                            onClick={() => setHideConstraints(!hideConstraints)}>
                            {hideConstraints ? "Show obstacles on map" : "Hide obstacles on map"}
                        </ActionButton>
                        <ul className={styles.legend}>
                            <li data-key="selected">Selected edge</li><li data-key="cut">Inward cut</li><li data-key="fill">Outward slope</li>
                            {(finish.some(join => join.material === "dirt" && join.surface.length) ||
                                changedEdges.some(edge => edge.treatment === "outward")) && <li data-key="dirt">Dirt surface</li>}
                            {finish.some(join => join.fence.length) && <li data-key="existing">Proposed corner fence</li>}
                            <li data-key="proposed">Waste route</li>
                            {zones.some(zone => zone.treatment === "wall") && <li data-key="wall">Prior wall draft</li>}
                            {recordedReceiver && <li data-key="recorded">Completed placement</li>}
                            {!hideConstraints && activeLayers.map(layer=><li data-key="feature" key={layer.name} style={{color:layer.color}}>{layer.name}</li>)}
                        </ul>
                        {inspection && <section className={styles.conflictPanel} aria-label="Unavailable grading choice">
                            <h3 aria-live="polite">{`${inspection.label} unavailable on Edge ${selected.index + 1}`}</h3>
                            {"reason" in inspection && inspection.reason && <><p>{inspection.reason}</p>{compareButton(inspection.reason)}</>}
                            {!("ratio" in inspection) && inspectedMinimums?.distances.slopes.some(item => item.edge.index === edgeIndex) &&
                                <p>{`Shortest slope run uses ${gradeLabel(ratios[0])}.`}</p>}
                            {inspectedMinimums?.checks[selected.index].map(check => <p key={check.label}>{describeDistanceCheck(check)}</p>)}
                            {inspectedMinimums?.notices[selected.index].map(notice => <p key={notice}>{notice}</p>)}
                            {conflictNames.length > 0 && <><p>The map highlights the conflicting footprints in red.</p>
                            <ul aria-label="Conflicting obstacles" className={styles.conflictNames} data-landfill-scroll="" tabIndex={0}>
                                {conflictNames.map(name => <li key={name}>{name}</li>)}
                            </ul>
                            {reviewFarm && !!farmKeys.length && <>
                                <p>Checking a decoration closes this draft without saving. Only standalone decorations can be removed.
                                    Review and confirm removal separately in Pre-capping, then survey again.</p>
                                {farmKeys.map(id => <ActionButton key={id} disabled={saving || fittingShoulder || surveyProgress > 0}
                                    onClick={() => reviewFarm(id)}>Check Agriculture Surface 01 #{id} in Pre-capping</ActionButton>)}
                            </>}
                            </>}
                            {!readOnlyPreview && !activeSubsection && !takenSections.length && inspectedChoice &&
                                (inspectedChoice.treatment === "outward" || inspectedChoice.treatment === "hybrid") && <>
                                    <p>Find a shorter section by slope. A successful check selects the fitted section for review.</p>
                                    <div className={styles.buttonRow}>
                                        {ratios.map(ratio => <ActionButton key={ratio}
                                            disabled={saving || fittingShoulder || surveyProgress > 0}
                                            tooltip={`Check 1:${ratio} (${+(100 / ratio).toFixed(1)}%) along this edge`}
                                            onClick={() => void fitShoulderSubsection({ ...inspectedChoice, ratio }, true)}>
                                            {`1:${ratio}`}
                                        </ActionButton>)}
                                    </div>
                                    {fitFeedback && <p role="status">{fitFeedback}</p>}
                                </>}
                            <ActionButton onClick={() => setInspectKey(undefined)}>Clear explanation</ActionButton>
                        </section>}
                        <section className={styles.plat} aria-label="Nearby constraints">
                            <h3>Locate nearby constraints (optional)</h3>
                            {needsPlatSurvey && surveyProgress === 0 && <p>Survey the site to measure waste and find receiving areas.</p>}
                            <ActionButton disabled={saving || surveyProgress > 0} onClick={conductSurvey}>
                                {surveyProgress > 0 ? "1. Surveying..." : surveyFeedback.startsWith("Plat survey stopped.") ? "1. Retry plat survey" : "1. Conduct plat survey"}
                            </ActionButton>
                            {surveyProgress > 0 ? <PlatSurveyProgress progress={surveyProgress} /> :
                                surveyFeedback && <p role="status">{surveyFeedback}</p>}
                            <ActionButton disabled={!constraints || surveyProgress>0} onClick={() => setView("obstacles")}>2. Open detailed obstacle map</ActionButton>
                            {constraints && <>
                                <div className={styles.platReasons} aria-label="Blocked grading options" data-landfill-scroll="" tabIndex={0}>
                                    {optionScreen.current.length > 0 && <p className={styles.warning}>
                                        {`Current draft conflicts with ${blockerSummary(optionScreen.current)}.`}
                                    </p>}
                                    {optionScreen.treatments.filter(option => option.blockedBy.length > 0).map(option =>
                                        <p key={option.id} className={styles.warning}>
                                            {`${option.label} ${option.candidate?.section ? "available on a shorter section" : option.candidate ? "needs adjustment" : "blocked"} | ${blockerSummary(option.blockedBy)}`}
                                        </p>)}
                                    {reviewFarm && [...new Set(optionScreen.treatments.flatMap(option =>
                                        option.candidate?.section ? option.blockedBy.flatMap(f => f.farmKey ? [f.farmKey] : []) : []
                                    ))].map(id => <ActionButton key={id} disabled={saving || fittingShoulder || surveyProgress > 0}
                                        tooltip="Closes this draft without saving. Removal requires a separate confirmation in Pre-capping."
                                        onClick={() => reviewFarm(id)}>Review Agriculture Surface 01 #{id} in Pre-capping</ActionButton>)}
                                </div>
                                {optionResult && optionScreen.treatments.every(option => !option.blockedBy.length) && !optionScreen.current.length &&
                                    <p>No mapped obstacle found on this edge. Slope fit and waste relocation are checked separately.</p>}
                                
                            </>}
                        </section>
                        <EdgeSection edge={selected} choice={choice} samples={survey.profiles} />
                    </div>
                    <AfterUse screen={screen} zones={zones} hasRecordedReceiver={!!recordedReceiver} />
                </div>
            </div>
            {needsConsent && <div className={styles.conversionConsent}>
                <div className={styles.consentRow}>
                <ActionButton disabled={saving || approved || !!approveReason || !!fitBlock || fittingShoulder || approvalPending} tooltip={approveReason || fitBlock || "Acknowledge possible limits on later site conversions."} checked={consent} toggle={consent} onClick={()=>setConsent(checked=>!checked)}>
                    <span className={styles.consentBox}/><span>I understand that some waste relocation layouts may permanently limit future site conversions.</span>
                </ActionButton>
                <FailureInfo label="About conversion limits" reason="See Conversion preview in the top toolbar. Mound height, spacing and pad size can limit future site uses." /></div>
                <svg width="92" height="25" viewBox="0 0 92 25"><path d="M39 2 H53 V11 H61 L46 23 L31 11 H39 Z" fill={consent && !approveReason && !fitBlock?"#91ef99":"none"} stroke="white" strokeWidth="2"/></svg>
            </div>}
            <footer className={styles.footer}>
                <div className={styles.saveState}>
                     {approvalPending && <PreviewJobStatus label="Checking the planned grading" job={subsections.length ? subsectionsJob : earthworkJob} />}
                    <PreviewJobStatus label="Checking waste destinations" job={moundJob} />
                    {saving && showSaving ? <ProgressGauge label="Saving draft" percent={saveProgress} detail={`${saveProgress}%`} /> :
                        <span role="status" className={approvalInRed ? styles.approvalWarning : undefined}>
                            {approved ? "Return to Pre-capping to confirm." : approveReason || fitBlock || (saveProgress === -1 ? saveFeedback : "") || (hasRatioPreview ?
                            "Begin Pre-capping checks the site again before work starts." :
                            "Save to review this plan in Pre-capping.")}</span>}
                </div>
                <div className={styles.footerActions}>
                    {fittingShoulder && <ActionButton onClick={cancelShoulderFit}>Cancel subsection search</ActionButton>}
                    <ActionButton disabled={(!dirty && !selectedDefault) || saving || approved} tooltip="Restore the last saved draft." onClick={() => {
                        setInspectKey(undefined); setAdjustment(""); setFitFeedback(""); setChoices(baseline); setChoiceMade(false);
                        setSelectedDefault(false);
                        setSubsections(storedSubsections.map(({ edge, grade }, index) => ({ edge, grade, id: index + 1 })));
                        setActiveSubsectionId(undefined);
                        setReviewedSubsections(new Set(storedSubsections.flatMap(({ edge }, index) => [`${edge}:0`, `${edge}:${index + 1}`])));
                        setApprovalAttempted(false);
                        setCollapsedGroups(new Set());
                    }}>Reset choices</ActionButton>
                    {lateOutward ? <ActionButton onClick={cancel}>Close study</ActionButton> : <ActionButton className={styles.approveDesign}
                        disabled={(consentMissing && !approveReason) || saving || approved || fittingShoulder || (!!fitBlock && !approveReason)} locked={!!approveReason} ariaDisabled={!!approveReason}
                        appearance={approvalInRed ? incompleteApprovalStyle : undefined}
                        tooltip={approveReason || fitBlock || (consentMissing ? "Acknowledge the conversion limits above Save." : undefined)}
                        onLockedClick={() => {
                            setApprovalAttempted(true);
                            if (missingMoundEdge) {
                                selectEdge(missingMoundEdge.index);
                                setMoundRequest(n=>n+1);
                                setCollapsedGroups(previous => {
                                    const next = new Set(previous);
                                    next.delete(`${missingMoundEdge.index}:singleMound`);
                                    next.delete(`${missingMoundEdge.index}:dispersedMounds`);
                                    return next;
                                });
                            } else if (needsIndependentTrim) {
                                selectEdge(needsIndependentTrim.index);
                                setOpenSection(`${needsIndependentTrim.index}:section`);
                                setCollapsedGroups(previous => {
                                    const next = new Set(previous);
                                    next.delete(`${needsIndependentTrim.index}:section`);
                                    return next;
                                });
                            }
                        }}
                        onClick={()=>{ if(!consentMissing && !fitBlock && !approveReason) approveDraft(); }}>
                        {approved ? "Plan saved" : saving && showSaving
                            ? (connectedOutward || interiorConstruction || mixedShoulder ? "Calculating..." : "Saving...")
                            : "Save grading plan"}
                    </ActionButton>}
                </div>
            </footer></>}
        </section>
        {sharePrompt && <div className={styles.overlay}>
            <section className={styles.dialog} style={{width:"620px",padding:"20px",whiteSpace:"normal"}} role="dialog" aria-modal="true" aria-label="Combine waste">
                <h3>Combine waste or keep it separate?</h3>
                <div style={{width:"100%",whiteSpace:"normal",marginBottom:"8px"}}>{"Edge "+(selected.index+1)+" - "+moundName(sharePrompt)+(typeof sharePrompt==="number"?" ("+activeSpacing+")":"")}</div>
                <div style={{width:"100%",whiteSpace:"normal"}}>{"Combine with "+donors.map(e=>"Edge "+(e.index+1)).join(", ")+"?"}</div>
                <div style={{width:"100%",whiteSpace:"normal"}}>{typeof sharePrompt==="number"?"All listed edges would share "+sharePrompt+" equal mounds.":"All listed edges would share one destination."}</div>
                <div style={{width:"100%",whiteSpace:"normal",color:"#ffdbac",marginBottom:"12px"}}>Larger mounds and pads can limit future conversion.</div>
                <PreviewJobStatus label="Checking the combined volume" job={mergeJob}/>
                {mergeJob.value && !mergeJob.value.has(sharePrompt) && <p className={styles.warning}>Only separate layouts fit. Try another spacing or shape.</p>}
                <ActionButton onClick={()=>{update({inwardLayout:sharePrompt,spacing:typeof sharePrompt==="number"?activeSpacing:undefined});setCombineEdge(undefined);setSharePrompt(undefined);setGroupOpen("singleMound",false);setGroupOpen("dispersedMounds",false);}}>Keep separate</ActionButton>
                {mergeJob.value?.has(sharePrompt) && <ActionButton onClick={()=>{setSelectedDefault(false);setChoiceMade(true);setChoices(combinedChoices(sharePrompt));setCombineEdge(undefined);setSharePrompt(undefined);setGroupOpen("singleMound",false);setGroupOpen("dispersedMounds",false);}}>Confirm combined layout</ActionButton>}
                <ActionButton onClick={()=>{setSharePrompt(undefined);setCombineEdge(undefined);}}>Cancel</ActionButton>
            </section>
        </div>}
        {comparison && <div className={styles.overlay}>
            <section className={styles.dialog + " " + styles.relocationWindow} ref={comparisonDialog}
                role="dialog" aria-modal="true" aria-label="Compare grading options" tabIndex={-1}
                onKeyDown={event => {
                    event.stopPropagation();
                    if (event.key === "Escape") { event.preventDefault(); showComparison(undefined); }
                    if (event.key !== "Tab") return;
                    const buttons = comparisonDialog.current?.querySelectorAll<HTMLElement>("button");
                    if (!buttons?.length) return;
                    const current = Array.from(buttons).findIndex(button => button === document.activeElement);
                    event.preventDefault();
                    buttons[current < 0 ? (event.shiftKey ? buttons.length - 1 : 0)
                        : (current + (event.shiftKey ? -1 : 1) + buttons.length) % buttons.length].focus();
                }}>
                <header className={styles.header}>
                    <h2>Compare grading options</h2>
                    <span>Preview only</span>
                </header>
                <div className={styles.relocationBody} data-landfill-scroll="">
                    <div className={styles.comparisonTabs}>
                        <ActionButton toggle={!showOverlap} onClick={() => setShowOverlap(false)}>Waste relocation</ActionButton>
                        <ActionButton toggle={showOverlap} onClick={() => setShowOverlap(true)}>Slope overlap</ActionButton>
                    </div>
                    {showOverlap ? (scenario ? <div className={styles.relocationLayout}>
                        <div className={styles.relocationList} data-landfill-scroll="">
                            {overlapRows.map((row,i) => <div key={i} data-picked={row === scenario ? "yes" : "no"}>
                                {i % 3 === 0 && <p>{"Edges "+(row.span.edge+1)+" and "+(row.span.other+1)}</p>}
                                <ActionButton toggle={row === scenario} onClick={() => setOverlapScenario(i)}><span className={styles.compareRadio}/><span>{row.label}</span></ActionButton>
                            </div>)}
                        </div>
                        {(() => {
                            const {span, left, right} = scenario;
                            const space = span.available - left - right;
                            const edgeColor=(i:number)=>i===selected.index?"#ff9138":"#ffea49";
                            const caption=(i:number)=>i===selected.index?"Orange shows this edge (Edge "+(i+1)+")":"Yellow shows Edge "+(i+1);
                            const scale = 360 / Math.max(span.available, left, right, 1);
                            const end = 20 + span.available * scale;
                            const fromRight = end - right * scale;
                            return <div className={styles.relocationMap}>
                                <strong>{space < -.01 ? distanceLabel(-space) + " short" : distanceLabel(Math.max(0,space)) + " clear at this point"}</strong>
                                <p>{"At "+distanceLabel(span.station)+" along Edge "+(span.edge+1)+", there is "+distanceLabel(span.available)+" of room."}</p>
                                <svg viewBox="0 0 400 94" style={{height:"108px"}} aria-label="Slope widths across the site">
                                    <rect x="20" y="10" width={end-20} height="74" fill="#374642"/>
                                    <rect x="20" y="15" width={left*scale} height="29" fill={edgeColor(span.edge)}/>
                                    <rect x={fromRight} y="50" width={right*scale} height="29" fill={edgeColor(span.other)}/>
                                    {space < -.01 && left > 0 && right > 0 && <rect x={Math.max(20,fromRight)} y="10" width={Math.max(0, Math.min(end,20+left*scale)-Math.max(20,fromRight))} height="74" fill="#f0564d"/>}
                                </svg>
                                <p>{caption(span.edge)+" ("+distanceLabel(left)+")."}</p><p>{caption(span.other)+" ("+distanceLabel(right)+")."}</p><p>Red shows shared ground.</p>
                                <p>This compares widths at one crossing. Check the full slope and waste placement again after editing.</p>
                            </div>;
                        })()}
                    </div> : <p>No opposing slopes overlap at the surveyed crossings in this draft.</p>) : previewOption ? <>
                    <p>{"Keep Edge "+(kept+1)+". Place "+Math.round(previewOption.volume).toLocaleString()+" cubic m of waste after changing "+edgeNames(previewOption.freed)+"."}</p>
                    <div className={styles.relocationLayout}>
                        <div className={styles.relocationList} data-landfill-scroll="">
                            {[comparison, reverseFit.value ?? []].map((rows,direction) => {
                                const currentName="this edge (Edge "+(selected.index+1)+")";
                                const title = direction ? "Change "+currentName+", keep "+(rivals.length===1 ? edgeNames(rivals) : "another edge")
                                    : "Change "+(rivals.length===1 ? edgeNames(rivals) : "other grades")+", keep "+currentName;
                                return <div key={direction}>
                                    <ActionButton className={styles.compareHeader} onClick={()=>setOpenDirection(openDirection===direction?-1:direction)}>
                                        {(openDirection===direction?"- ":"+ ")+title}
                                    </ActionButton>
                                    {openDirection===direction && <div>
                                        {!!direction && <PreviewJobStatus job={reverseFit} label="Checking the other edge"/>}
                                        {!rows.length && !reverseFit.pending && <p>No independently verified layouts for this direction.</p>}
                                        {rows.map((row,i)=>{
                                            const id=direction?forwardCount+i:i;
                                            return <div key={id} data-picked={pickedOption===id?"yes":"no"}>
                                                <ActionButton toggle={pickedOption===id} onClick={()=>pickOption(id)}>
                                                    <span className={styles.compareRadio}/><span>{rivals.length===1?row.label.split(" / change ")[0]:row.label+(row.kept!=null?" / keep Edge "+(row.kept+1):"")}</span>
                                                </ActionButton>
                                            </div>;
                                        })}
                                    </div>}
                                </div>;
                            })}
                        </div>
                        <div className={styles.relocationMap}>
                            {(() => {
                                const {minX,minZ,maxX,maxZ}=compareBounds;
                                const scale=Math.max(maxX-minX,maxZ-minZ)/310;
                                const y=(z:number)=>maxZ+minZ-z;
                                const ids=[selected.index,...(previewOption.kept!=null?[kept]:previewOption.freed)];
                                return <svg aria-label="Mound locations" viewBox={[minX-45*scale,minZ-40*scale,maxX-minX+90*scale,maxZ-minZ+80*scale].join(" ")}>
                                    <polygon points={outline.map(([x,z])=>x+","+y(z)).join(" ")} fill="#345346" stroke="#fff" strokeWidth={scale}/>
                                    {previewOption.mounds.map((m,i)=><circle key={i} cx={m.point[0]} cy={y(m.point[1])} r={m.radius} fill="#59dad1" stroke="#fff" strokeWidth={scale}/>)}
                                    {previewOption.label.includes("flat pad") && previewOption.mounds.map((m,i)=><circle key={"pad"+i} cx={m.point[0]} cy={y(m.point[1])} r={previewOption.label.startsWith("Central")?6:m.radius*.45} transform={previewOption.label.startsWith("Oblong")?"translate(0 "+(y(m.point[1])*.26)+") scale(1 .74)":undefined} fill="#fff" />)}
                                    {frontageEdges?.map(i=>{
                                        const e=edges[i]; if(!e)return null;
                                        const a=e.start,b=e.end;
                                        const x=(a[0]+b[0])/2,z=y((a[1]+b[1])/2);
                                        return <g key={"building"+i}>
                                            <line x1={a[0]} y1={y(a[1])} x2={b[0]} y2={y(b[1])} stroke="#ded3fa" strokeWidth={4*scale}/>
                                            <polygon fill="#ded3fa" stroke="#252338" strokeWidth={scale} points={[[-13,8],[-13,-6],[-6,-12],[1,-6],[1,-2],[7,-2],[7,-16],[12,-16],[12,8]].map(([dx,dz])=>(x+dx*scale)+","+(z+dz*scale)).join(" ")}/>
                                        </g>;
                                    })}
                                    {ids.map(i=>{
                                        const {start,end}=edges[i], color=i===selected.index?"#ff9138":"#ffea49";
                                        const half=i===selected.index?95:47;
                                        const mx=(start[0]+end[0])/2, my=y((start[1]+end[1])/2);
                                        const x=Math.max(minX+(half-40)*scale,Math.min(maxX-(half-40)*scale,mx));
                                        const first=edges[selected.index];
                                        const top=y((first.start[1]+first.end[1])/2)<(minZ+maxZ)/2;
                                        const cy=(i===selected.index?top:!top)?minZ-24*scale:maxZ+24*scale;
                                        return <g key={i}>
                                            <line x1={start[0]} y1={y(start[1])} x2={end[0]} y2={y(end[1])} stroke={color} strokeWidth={5*scale}/>
                                            <line x1={mx} y1={my} x2={x} y2={cy} stroke={color} strokeWidth={scale}/>
                                            <rect x={x-half*scale} y={cy-11*scale} width={2*half*scale} height={22*scale} fill={color}/>
                                            <text x={x} y={cy+5*scale} textAnchor="middle" fontSize={15*scale} fill="#171717">{i===selected.index?"This edge (Edge "+(i+1)+")":"Edge "+(i+1)}</text>
                                        </g>;
                                    })}
                                </svg>;
                            })()}
                            <strong>{previewOption.label.split(" / change ")[0]}</strong>{previewOption.label.startsWith("Wide") || previewOption.label.startsWith("Oblong")?<p>White shows the proposed flat top. Size and direction are illustrative until the terrain check.</p>:previewOption.label.includes("flat pad")?<p>White center = level pad, 12 m across.</p>:previewOption.label.startsWith("Central mound")?<p>Rounded summit without a level pad.</p>:null}
                            <p>Orange marks this edge. Yellow marks the earlier choice. Teal shows mounds. Lavender marks the main building frontage.</p>
                        </div>
                    </div>
                    <p>Mound style, size, number and location can affect which conversions are available. See Conversion preview in the grading window for details.</p>
                    </> : <p>No alternative mound layouts were supplied for this conflict. Check Waste relocation in the editor.</p>}
                </div>
                <footer className={styles.footer}>
                    <span>Comparing layouts leaves your grading plan unchanged.</span>
                    <ActionButton label="Close comparison" onClick={() => showComparison(undefined)}>Close</ActionButton>
                </footer>
            </section>
        </div>}
    </div>, document.querySelector("[data-landfill-overlay]") ?? document.body);
}
