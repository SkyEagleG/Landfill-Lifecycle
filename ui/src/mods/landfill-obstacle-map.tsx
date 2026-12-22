import React, { useId, useMemo, useRef, useState } from "react";
import { ActionButton } from "./landfill-ui-controls";
import { getBounds } from "./landfill-grading-draft-model";
import type { Edge, MapPoint, Zone } from "./landfill-grading-draft-model";
import { buildingClearance, platClearanceDescription, platFeatureName, platLayers, platPaths } from "./landfill-plat-survey";
import type { PlatFeature, SurveyBounds } from "./landfill-plat-survey";
import styles from "./landfill-grading-draft.module.scss";

const drawOrder = [8, 7, 5, 17, 18, 6, 16, 0, 12, 1, 15, 14, 13, 3, 2, 11, 4, 10, 19, 9];
const keyOrder = [8, 18, 13, 14, 15, 1, 12, 0, 2, 11, 9, 10, 19, 6, 16, 17, 5, 7, 3, 4];
const mapPoints = (points: readonly MapPoint[]) => points.map(([x, z]) => `${x},${-z}`).join(" ");
type Camera = { center: MapPoint; fraction: number };

function contains(feature: PlatFeature, x: number, z: number) {
    if (x < feature.minX || x > feature.maxX || z < feature.minZ || z > feature.maxZ) return false;
    const polygon = feature.polygon;
    if (!polygon?.length) return true;
    let inside = false;
    for (let i = 0, j = polygon.length - 1; i < polygon.length; j = i++) {
        const [ax, az] = polygon[i], [bx, bz] = polygon[j];
        if ((az > z) !== (bz > z) && x < ax + (z - az) * (bx - ax) / (bz - az)) inside = !inside;
    }
    return inside;
}

function clampCamera(camera: Camera, survey: SurveyBounds): Camera {
    const minimum = Math.min(.12, 96 / Math.max(survey.maxX - survey.minX, survey.maxZ - survey.minZ));
    const fraction = Math.max(minimum, Math.min(1, camera.fraction));
    const halfX = (survey.maxX - survey.minX) * fraction / 2;
    const halfZ = (survey.maxZ - survey.minZ) * fraction / 2;
    const x = Math.max(survey.minX + halfX, Math.min(survey.maxX - halfX, camera.center[0]));
    const z = Math.max(survey.minZ + halfZ, Math.min(survey.maxZ - halfZ, camera.center[1]));
    return { center: [x, z], fraction };
}

export function ObstacleMap({ features, surveyedBounds, outline, edge, zones, conflictPath, conflictNames, terrainStep }: {
    terrainStep?: readonly number[];
    features: readonly PlatFeature[]; surveyedBounds?: SurveyBounds; outline: readonly MapPoint[]; edge: Edge; zones: readonly Zone[];
    conflictPath?: string; conflictNames?: readonly string[];
}) {
    const [camera, setCamera] = useState<Camera>();
    const [hidden, setHidden] = useState<ReadonlySet<number>>(new Set());
    const [inspected, setInspected] = useState<PlatFeature>();
    const [showGrading, setShowGrading] = useState(false);
    const drag = useRef<{ mouse: MapPoint; view: Camera; metresPerPixel: number }>();
    const moved = useRef(false);
    const clipId = `plat-viewport-${useId().replace(/:/g, "")}`;
    const { groups, paths } = useMemo(() => {
        const groups: PlatFeature[][] = platLayers.map(() => []);
        for (const feature of features) groups[feature.kind]?.push(feature);
        return { groups, paths: platPaths(features) };
    }, [features]);
    const lot = useMemo(() => getBounds(outline), [outline]);
    const bands = useMemo(() => terrainStep ? groups[13].map(feature => ({
        path: platPaths([feature])[13], radius: buildingClearance(feature, terrainStep)
    })) : [], [groups, terrainStep]);
    const survey = surveyedBounds ?? { minX: lot.minX - 52, minZ: lot.minZ - 52, maxX: lot.maxX + 52, maxZ: lot.maxZ + 52 };
    const surveyWidth = survey.maxX - survey.minX, surveyHeight = survey.maxZ - survey.minZ;
    const overview: Camera = { center: [(survey.minX + survey.maxX) / 2, (survey.minZ + survey.maxZ) / 2], fraction: 1 };
    const view = clampCamera(camera ?? overview, survey);
    const width = surveyWidth * view.fraction, height = surveyHeight * view.fraction;
    const x = view.center[0] - width / 2, y = -view.center[1] - height / 2;
    const pad = view.fraction === 1 ? Math.max(12, Math.max(lot.maxX - lot.minX, lot.maxZ - lot.minZ) * .06) : 0;
    const frameWidth = width + 2 * pad, frameHeight = height + 2 * pad;
    const stroke = Math.max(.25, Math.max(width, height) / 550);
    const scale = width < 180 ? 10 : width < 330 ? 25 : width < 600 ? 50 : width < 1100 ? 100 : 200;
    const visibleLayers = drawOrder.filter(kind => !hidden.has(kind) && paths[kind]);
    const inspectedPath = useMemo(() => inspected ? platPaths([inspected])[inspected.kind] : "", [inspected]);
    const visibleZones = zones.filter(zone => zone.edge.index === edge.index);
    const graded = showGrading ? zones.filter(z => z.treatment === "outward" || z.treatment === "inward") : [];
    const hybridEdges = new Set(graded.filter(z => z.side < 0 && graded.some(i => i.side > 0 && i.edge.index === z.edge.index)).map(z => z.edge.index));
    const mapped = keyOrder.filter(kind => kind === 8 || kind === 18 || groups[kind].length);
    const empty = keyOrder.filter(kind => !mapped.includes(kind));
    const allHidden = mapped.every(kind => !groups[kind].length || hidden.has(kind));

    const focusTarget = (() => {
        const focus = getBounds([edge.start, edge.end, ...visibleZones.flatMap(zone => zone.points)]);
        return clampCamera({
            center: [(focus.minX + focus.maxX) / 2, (focus.minZ + focus.maxZ) / 2],
            fraction: Math.max((focus.maxX - focus.minX + 50) / surveyWidth, (focus.maxZ - focus.minZ + 50) / surveyHeight),
        }, survey);
    })();
    const focused = Math.abs(view.fraction-focusTarget.fraction)<1e-6 &&
        view.center.every((v,i)=>Math.abs(v-focusTarget.center[i])<.001);
    const zoom = (ratio: number) => setCamera(clampCamera({ ...view, fraction: view.fraction * ratio }, survey));
    const metresPerPixel = (rect: DOMRect) => Math.max(frameWidth / rect.width, frameHeight / rect.height);
    const inspectAt = (event: React.MouseEvent<HTMLDivElement>) => {
        if (moved.current) return;
        const rect = event.currentTarget.getBoundingClientRect();
        const scale = metresPerPixel(rect);
        const mapX = view.center[0] + (event.clientX - rect.left - rect.width / 2) * scale;
        const mapZ = view.center[1] - (event.clientY - rect.top - rect.height / 2) * scale;
        if (mapX < x || mapX > x + width || mapZ > -y || mapZ < -y - height) {
            setInspected(undefined);
            return;
        }
        for (const kind of [...visibleLayers].reverse()) {
            const feature = groups[kind].find(candidate => contains(candidate, mapX, mapZ));
            if (feature) {
                setInspected(feature);
                return;
            }
        }
        setInspected(undefined);
    };
    const toggleLayer = (kind: number) => {
        const next = new Set(hidden);
        if (next.has(kind)) next.delete(kind);
        else next.add(kind);
        if (next.has(inspected?.kind ?? -1)) setInspected(undefined);
        setHidden(next);
    };
    const toggleAllLayers = () => {
        setHidden(new Set(allHidden ? [] : keyOrder));
        if (!allHidden) setInspected(undefined);
    };

    return <div className={styles.obstacleLayout}>
        <div className={styles.obstacleCanvas}>
            <div className={styles.obstacleTools}>
                <ActionButton disabled={view.fraction >= 1} onClick={() => setCamera(undefined)}>Fit survey</ActionButton>
                <ActionButton disabled={focused} onClick={() => setCamera(focusTarget)}>{`Focus Edge ${edge.index + 1}`}</ActionButton>
                <ActionButton disabled={clampCamera({ ...view, fraction: 0 }, survey).fraction === view.fraction}
                    onClick={() => zoom(.7)}>Zoom in</ActionButton>
                <ActionButton disabled={view.fraction >= 1} onClick={() => zoom(1 / .7)}>Zoom out</ActionButton>
                <ActionButton toggle={showGrading} onClick={() => setShowGrading(!showGrading)}
                    tooltip="Show inward cuts, outward shoulders and both sides of Hybrid slopes.">Grading selection view</ActionButton>
                <span>Zoom in, then drag to pan</span>
            </div>
            <div className={styles.obstacleViewport}>
                <svg viewBox={`0 0 ${frameWidth} ${frameHeight}`} preserveAspectRatio="xMidYMid meet" role="img"
                    data-world-window={`${x},${-y - height},${x + width},${-y}`}
                    aria-label="Obstacle positions on the surveyed landfill">
                    <defs>
                        <clipPath id={clipId}><rect x={pad} y={pad} width={width} height={height} /></clipPath>
                        {showGrading && <clipPath id={`${clipId}-outside`}>
                            <path clipRule="evenodd" fillRule="evenodd"
                                d={`M${survey.minX},${-survey.maxZ} H${survey.maxX} V${-survey.minZ} H${survey.minX} Z M${mapPoints(outline).replace(/ /g, " L")} Z`} />
                        </clipPath>}
                        {showGrading && <clipPath id={`${clipId}-inside`}><polygon points={mapPoints(outline)} /></clipPath>}
                    </defs>
                    <g clipPath={`url(#${clipId})`}>
                        <g transform={`translate(${pad - x} ${pad - y})`}>
                            <rect x={survey.minX} y={-survey.maxZ} width={surveyWidth} height={surveyHeight}
                                fill="#253431" stroke="#ccb992" strokeWidth={4 * stroke} strokeDasharray={`${9 * stroke} ${6 * stroke}`} />
                            <polygon points={mapPoints(outline)} fill="#355649" />
                            {!hidden.has(13) && bands.map((band,i) => <path key={`clearance-${i}`} d={band.path}
                                fill="none" stroke="#ffac44" strokeWidth={2 * band.radius} strokeLinejoin="round" strokeOpacity=".72" />)}
                            {visibleLayers.map(kind => <path key={kind} data-plat-layer={kind} d={paths[kind]}
                                fill={platLayers[kind].color} fillOpacity={kind === 8 ? .34 : kind === 5 || kind === 7 ? .32 : .68}
                                stroke={platLayers[kind].color} strokeOpacity={kind === 8 ? .95 : .86} strokeWidth={stroke} />)}
                            {graded.map((zone,i) => {
                                const outside = zone.side < 0, hybrid = hybridEdges.has(zone.edge.index);
                                const color = hybrid ? (outside ? "#dc9aff" : "#55e2cb") : outside ? "#f6a075" : "#68baff";
                                return <polygon key={i} data-outward-grading={outside ? zone.edge.index + 1 : undefined}
                                    points={mapPoints(zone.points)} clipPath={`url(#${clipId}-${outside ? "outside" : "inside"})`}
                                    fill={color} fillOpacity=".53" stroke={color} strokeWidth={stroke * 2.4}>
                                    <title>{`Edge ${zone.edge.index + 1} ${hybrid ? "Hybrid " : ""}${outside ? "shoulder" : "inward cut"}`}</title>
                                </polygon>;
                            })}
                            {graded.filter(z => z.side > 0 && z.crestLine).map((z,i) =>
                                <polyline key={`crest-${i}`} points={mapPoints(z.crestLine!)} fill="none" stroke="#fff" strokeWidth={stroke*2} strokeDasharray={`${stroke*5} ${stroke*3}`} />)}
                            <polygon points={mapPoints(outline)} fill="none" stroke="#c5e0cf" strokeWidth={stroke * 1.9} />
                            <line x1={edge.start[0]} x2={edge.end[0]} y1={-edge.start[1]} y2={-edge.end[1]}
                                stroke="#ffd396" strokeWidth={stroke * 3} />
                            {conflictPath && <path data-conflict-highlight d={conflictPath} className={styles.conflictHighlight} strokeWidth={stroke * 2.2} />}
                            {inspectedPath && <path d={inspectedPath} fill="none" stroke="#fff4d8" strokeWidth={stroke * 2.8} />}
                        </g>
                        <g transform={`translate(${pad + 14 * stroke} ${pad + height - 24 * stroke})`} aria-label={`${scale} metre scale`}>
                            <path d={`M0 0V${6 * stroke}H${scale}V0`} stroke="#f1e9d1" fill="none" strokeWidth={stroke} />
                            <text x="0" y={19 * stroke} fill="#f1e9d1" fontSize={11 * stroke}>{`${scale} m`}</text>
                        </g>
                    </g>
                </svg>
                <div className={styles.obstacleHitArea} data-obstacle-hit-area tabIndex={0}
                    aria-label="Survey map. Use the arrow keys to pan when zoomed in."
                    onMouseDown={event => {
                        if (event.button !== 0) return;
                        moved.current = false;
                        drag.current = { mouse: [event.clientX, event.clientY], view,
                            metresPerPixel: metresPerPixel(event.currentTarget.getBoundingClientRect()) };
                    }}
                    onMouseMove={event => {
                        const start = drag.current;
                        if (!start) return;
                        const dx = event.clientX - start.mouse[0], dy = event.clientY - start.mouse[1];
                        if (!moved.current && Math.abs(dx) + Math.abs(dy) < 4) return;
                        moved.current = true;
                        setCamera(clampCamera({ fraction: start.view.fraction, center: [
                            start.view.center[0] - dx * start.metresPerPixel, start.view.center[1] + dy * start.metresPerPixel,
                        ] }, survey));
                    }}
                    onMouseUp={() => { drag.current = undefined; }} onMouseLeave={() => { drag.current = undefined; }}
                    onClick={inspectAt} onKeyDown={event => {
                        const directions: Record<string, MapPoint> = { ArrowLeft: [-1, 0], ArrowRight: [1, 0],
                            ArrowUp: [0, 1], ArrowDown: [0, -1] };
                        const direction = directions[event.key];
                        if (!direction) return;
                        event.preventDefault();
                        event.stopPropagation();
                        setCamera(clampCamera({ ...view, center: [view.center[0] + direction[0] * width / 6,
                            view.center[1] + direction[1] * height / 6] }, survey));
                    }} />
            </div>
        </div>
        <aside className={styles.obstacleKey} aria-label="Obstacle map key">
            <h3>Map key</h3>
            <ActionButton disabled={!mapped.length} onClick={toggleAllLayers}>
                {allHidden ? "Select all layers" : "Deselect all layers"}
            </ActionButton>
            <div className={styles.obstacleBoundary}>
                <div>Survey limit (dashed)</div>
                <div>Landfill outline</div>
                <div>Highlighted grading edge</div>
                {!hidden.has(13) && bands.length > 0 && <div style={{ color: "#ffac44" }}>
                    {`Main building clearance: ${[...new Set(bands.map(b => b.radius.toFixed(1)))].join(" / ")} m`}
                </div>}
                {showGrading && hybridEdges.size > 0 && <div>White dashes show the crest. Hybrid extends equally from it. Colors split at the boundary.</div>}
                {showGrading && <div>{graded.length ? <><span style={{color:"#f6a075"}}>Outward</span> / <span style={{color:"#68baff"}}>Inward</span> / <span style={{color:"#55e2cb"}}>Hybrid cut</span> / <span style={{color:"#dc9aff"}}>Hybrid shoulder</span></> : "No slopes selected"}</div>}
            </div>
            {!!conflictNames?.length && <div className={styles.obstacleConflicts}>
                <h4>Conflicting obstacles in red</h4>
                <ul aria-label="Conflicting obstacles" className={styles.conflictNames} data-landfill-scroll="" tabIndex={0}>
                    {conflictNames.map(name => <li key={name}>{name}</li>)}
                </ul>
            </div>}
            <div className={styles.obstacleLayers} data-landfill-scroll="">
                {mapped.map(kind => <ActionButton key={kind} disabled={!groups[kind].length} toggle={!!groups[kind].length && !hidden.has(kind)}
                    tooltip={`${groups[kind].length} mapped footprint pieces`} onClick={() => toggleLayer(kind)}>
                    <span className={styles.obstacleSwatch} style={{ backgroundColor: platLayers[kind].color }} aria-hidden />
                    {platLayers[kind].name}{!groups[kind].length && " · none mapped"}
                </ActionButton>)}
                {!!empty.length && <p className={styles.obstacleEmpty}>No footprints found for {empty.map(kind => platLayers[kind].name).join(", ")}.</p>}
            </div>
            <div className={styles.obstacleReading} aria-live="polite">
                <h4>Selected footprint</h4>
                {inspected ? <>
                    <p>{platFeatureName(inspected)}</p>
                    <p>{`X ${((inspected.minX + inspected.maxX) / 2).toFixed(1)} m | Z ${((inspected.minZ + inspected.maxZ) / 2).toFixed(1)} m`}</p>
                    <p>{platClearanceDescription(inspected)}</p>
                </> : <p>Select a footprint on the map to see its name and position.</p>}
            </div>
        </aside>
    </div>;
}
