import React, { useMemo, useEffect, useState } from "react";
import { bindValue, useValue, trigger } from "cs2/api";
import { decodeChoices } from "./landfill-grading-draft-model";
import type { Choices } from "./landfill-conversion-diagram";
import { planMeadow, previewFrame, phaseTicks, reservePresets, type Reserve, type Study, type Point } from "./meadow-preview-plan";

const geometry = bindValue<string>("landfillLifecycle", "meadowPreviewGeometry", "");

const quoteBinding = bindValue<string>("landfillLifecycle", "parkStudyResult", "");

export function applyStudy(data:Study | undefined, key:string, raw:string) {
    if (!data || !raw) return {study:data, note:"",mode:0};
    const [id,mode,soil,,hills,values] = JSON.parse(raw);
    if (id!==key || (mode!==2 && mode!==4 && mode!==30)) return {study:data,note:"",mode:0};
    if (soil===undefined) return {study:data,note:"Calculating on recorded heights…",mode};
    if (!Array.isArray(values) || values.length!==data[3].length || !Number.isFinite(soil) || soil<0 ||
        data[3].some((c,i)=>!Number.isInteger(values[i]) || values[i]>65535 || values[i]<Math.max(c[2],c[6]) ||
            (c[3]!==0 && values[i]!==c[2])))
        return {study:data,note:"No safe proposal. Showing recorded heights.",mode:0};
    const study:Study=[...data];
    study[3]=data[3].map((c,i)=>{const row=c.slice();row[7]=c[2];row[2]=values[i];return row;});
    return {study,mode,soil,note:(mode===2?"Low spots · pads protected":mode===30?"Fill Low Flat / summit target":hills+" rolling hills")+" · "+soil.toFixed(1)+" m³ extra soil · preview only"};
}

export function redistribution(study:Study | undefined,count:number) {
    const saved=study?.[4]?.split(":")[1];
    if (!saved) return "";
    const names=new Set<string>();
    for (const c of Object.values(decodeChoices(saved,count))) {
        const m=c.inwardLayout;
        if (!m) continue;
        names.add(typeof m==="number" ? m+" mounds" : ({
            crest:"Crest mound", central:"Central mound", plateau:"Flat-top mound", widePad:"Wide flat pad",
            oblongPad:"Oblong pad", uniform:"Uniform spread"
        })[m]);
    }
    return Array.from(names).join(" · ");
}

export function MeadowPreview({ site, choices, reserve }: { site: string; choices: Choices; reserve?: Reserve }) {
    const raw = useValue(geometry);
    const quote = useValue(quoteBinding);
    const refresh = () => trigger("landfillLifecycle", "readMeadowPreview", site);
    useEffect(() => {
        refresh();
        if (typeof window === "undefined") return;
        let timer:number;
        const update=()=>{ refresh(); timer=window.setTimeout(update,5000); };
        timer=window.setTimeout(update,5000);
        return ()=>window.clearTimeout(timer);
    }, [site]);
    const [edge,selectEdge] = useState(-1);
    const [trees,setTrees] = useState(ranges.park.treeDensity[0]);
    const [north,setNorth] = useState(false);
    const [phaseChoice, setPhase] = useState(3);
    const [layer, setLayer] = useState(4);
    const snapshot = useMemo(() => {
        try {
            const data = JSON.parse(raw);
            if (!Array.isArray(data) || data[0] !== site || !Array.isArray(data[1])) return;
            const outline: unknown[] = data[1];
            if (!outline.every(p => Array.isArray(p) && p.length === 2 && p.every(Number.isFinite))) return;
            return { outline: outline as Point[], ...applyStudy(data[2],site,quote) };
        } catch {
            return undefined;
        }
    }, [raw, site, quote]);
    const preview = useMemo(() => {
        try { return snapshot && planMeadow(snapshot.outline, choices, snapshot.study, reserve, north, trees, edge); }
        catch { return undefined; }
    }, [snapshot, choices.layout, choices.ground, choices.access, choices.features, choices.perimeter, reserve, north, trees, edge]);
    // This clock is local to the viewer, independent of city time and inventory.
    const [play,changePlay] = useState<{plan: typeof preview; tick:number; running:boolean} | null>(null);
    const playback = play && play.plan === preview ? play : null;
    const total = 4*phaseTicks;
    const tick = playback?.tick ?? (phaseChoice+1)*phaseTicks;
    const phase = Math.min(3,Math.max(0,Math.ceil(tick/phaseTicks)-1));
    useEffect(()=>{
        if(!playback?.running) return;
        const timer = window.setTimeout(()=>{
            changePlay(p=>p===playback ? {...p,tick:p.tick+1,running:p.tick+1<total} : p);
        },150);
        return ()=>window.clearTimeout(timer);
    },[playback]);
    const terrain = useMemo(() => {
        if (!layer || !snapshot?.study) return;
        const [, [sx,sy,sz,ox,oz,oy],, levels] = snapshot.study;
        const comparing=levels[0]?.[7]!==undefined;
        const view = !comparing && layer>=7 ? 4 : layer;
        const column = [0,4,5,6,2,0,0,7][view];
        const value = (p:number[])=>view===5?p[6]-p[5]:view===6?p[2]-p[6]:view===8?p[2]-p[7]:p[column];
        const delta = view===5 || view===6 || view===8;
        const zero = delta ? 0 : oy;
        const left = Math.min(...snapshot.outline.map(p=>p[0]));
        const bottom = Math.min(...snapshot.outline.map(p=>p[1]));
        let low = Infinity, high = -Infinity;
        for (const cell of levels) {
            low = Math.min(low,value(cell)); high = Math.max(high,value(cell));
        }
        let scaleLow=low,scaleHigh=high;
        if (comparing && !delta) for (const c of levels) {
            scaleLow=Math.min(scaleLow,c[2],c[4],c[5],c[6],c[7]);
            scaleHigh=Math.max(scaleHigh,c[2],c[4],c[5],c[6],c[7]);
        }
        const colors = ["#193463","#285579","#327b90","#339998","#67b89a","#accc98","#e3d691","#ffeebd"];
        const runs = colors.map(() => "");
        for (const cell of levels) {
            const bucket = Math.floor(7*(value(cell)-scaleLow)/Math.max(1,scaleHigh-scaleLow));
            runs[bucket] += "M"+cell[0]+" "+cell[1]+"h1v1h-1Z";
        }
        return { colors, runs, sx, sz, x: -ox-left-.5/sx, y: oz+bottom+.5/sz,
            label: (low/sy-zero).toFixed(1)+" to "+(high/sy-zero).toFixed(1)+" m · blue low, gold high"+(layer===5?" · capped minus recorded grade":layer===6?" · conversion minus cap":view===8?" · new soil only":comparing?" · shared scale":"") };
    }, [snapshot, layer]);
    if (!preview) return <p>Site preview unavailable. Select a landfill with a valid storage-area outline.</p>;
    const { outline, width, height, paths, entrances, pathWidth } = preview;
    const minX=snapshot ? Math.min(...snapshot.outline.map(p=>p[0])) : 0;
    const minZ=snapshot ? Math.min(...snapshot.outline.map(p=>p[1])) : 0;
    const frame = previewFrame(preview,tick);
    const candidates = frame.candidates;
    let x0 = 0, y0 = 0, x1 = width, y1 = height;
    for (const lines of [preview.access, preview.shoulders, preview.fence, paths])
        for (const line of lines) for (const [x,y] of line) {
            x0 = Math.min(x0,x); x1 = Math.max(x1,x);
            y0 = Math.min(y0,y); y1 = Math.max(y1,y);
        }
    const scale = Math.max(x1-x0, y1-y0) / 180;
    const radius = Math.max(0.7, scale);
    const padding = Math.max(4 * radius, pathWidth);
    const points = (line: Point[]) => line.map(([x, y]) => `${x},${height - y}`).join(" ");
    const entryLabel = entrances.length === 1 ? "1 proposed entrance" : `${entrances.length} proposed entrances`;
    return <>
        {snapshot?.study && <>
            <div>{redistribution(snapshot.study,outline.length)}</div>
            <Picks title="Compare ground" labels={["Recorded","Fill low · protect pads","Rolling hills"]}
                value={[0,2,4].indexOf(snapshot.mode)} onPick={i=>{
                    setLayer(4);
                    trigger("landfillLifecycle","studyParkShape",site,[0,2,4][i]);
                }}/>
            <div>{snapshot.note}</div>
        </>}
        {!reserve && <Amount title="Preview trees / ha" value={trees} range={ranges.park.treeDensity} change={setTrees}/>}
        {choices.access !== 2 && <div>Entrance edge
            {["Lower","Upper"].map((name,i)=><button type="button" key={name} aria-pressed={edge<0 && north===!!i}
                style={{backgroundColor:edge<0 && north===!!i?"#426959":"#383134",color:"#fff",padding:"4px"}}
                onClick={()=>{selectEdge(-1); setNorth(!!i);}}>{name}</button>)}
        </div>}
        {choices.access!==2 && <div>{edge<0 ? "Pick an outline edge on the map to move the entrance." :
            "Edge "+(edge+1)+(entrances.length ? " selected" : " has no clear approach. Pick another edge.")}</div>}
        <div role="status">{fitSummary(preview,choices,reserve)}</div>
        {snapshot?.study && <div>{preview.candidates.filter(c=>c.kind==="sapling").length} saplings · {preview.candidates.filter(c=>c.kind==="fixture").length} fixtures · {preview.entrances.length} entrances</div>}
        <div aria-label="Construction preview" style={{display:"flex", flexWrap:"wrap"}}>
            {["1 Saplings","2 Paths & gates","3 Fences","4 Furnishings"].map((name,i) =>
                <button key={name} type="button" aria-pressed={phase===i} onClick={()=>{changePlay(null); setPhase(i);}}
                    style={{backgroundColor: phase===i ? "#426959" : "#383134", color:"#fff", padding:"4px"}}>{name}</button>)}
        </div>
        <div>
            <button type="button" onClick={()=>changePlay({plan:preview,tick:0,running:true})}>
                {playback ? "Restart preview" : "Play build preview"}</button>
            {playback && tick<total && <button type="button" onClick={()=>changePlay({...playback,running:!playback.running})}>
                {playback.running ? "Pause" : "Resume"}</button>}
            {playback && <span> {Math.floor(tick*100/total)}% · preview time only</span>}
        </div>
        {snapshot?.study && <div>Lifecycle map · Topography layers</div>}
        {snapshot?.study && <div style={{display:"flex", flexWrap:"wrap"}}>
            {["Plan","Before grading","After grading","After capping",snapshot.study[3][0]?.[7]!==undefined ?
                (snapshot.mode===2?"Fill Low surface":"Hill surface") : "Proposed surface","Cap thickness","Fill above cap",
                ...(snapshot.study[3][0]?.[7]!==undefined?["Before proposal","Added soil"]:[])].map((name,i) =>
                <button key={name} type="button" aria-pressed={layer===i} onClick={()=>setLayer(i)}
                    style={{backgroundColor: layer===i ? "#995b44" : "#383134", color:"#fff", padding:"4px"}}>{name}</button>)}
        </div>}
        <svg role="img" aria-label={`${reserve ? "Nature Reserve" : "Meadow Park"} trail plan with ${entryLabel}`}
            viewBox={`${x0-padding} ${height-y1-padding} ${x1-x0 + 2 * padding} ${y1-y0 + 2 * padding}`}
            style={{ width: "100%", height: terrain ? "300px" : "210px" }}>
            {preview.shoulders.map((line,i) => <polygon key={i} points={points(line)} fill="#645740" />)}
            <polygon points={points(outline)} fill={["#34483a", "#415439", "#31493e"][choices.ground]}
                stroke="none" />
            {terrain && <g transform={`translate(${terrain.x} ${height+terrain.y}) scale(${1/terrain.sx} ${-1/terrain.sz})`}>
                {terrain.runs.map((d,i) => d && <path key={i} d={d} fill={terrain.colors[i]} />)}
            </g>}
            {reserve && preview.clearings.map(([x,y],i)=><circle key={i} cx={x} cy={height-y} r={9} fill="#849757" opacity={0.65} />)}
            {preview.access.map((line,i) => <polyline key={i} points={points(line)} stroke="#b39bf7" strokeWidth={radius} fill="none" />)}
            {phase>=2 && frame.fence.map((run, index) => <polyline key={index} points={points(run)}
                stroke="#d2c6b4" strokeWidth={radius} strokeLinecap="butt" fill="none" />)}
            {candidates.filter(c => c.kind==="sapling" || (phase===3 && (!terrain || c.kind==="fixture" || c.kind==="edge"))).map(({ id, point: [x, y], kind }) =>
                <circle key={id} cx={x} cy={height - y} r={kind === "sapling" ? radius*1.6 : kind === "fixture" ? radius * 1.25 : radius} stroke={kind==="sapling" ? "#16372b" : "none"} strokeWidth={radius/2}
                    fill={id==="lookout" ? "#fc91cb" : kind === "sapling" ? "#7bdf80" : kind === "fixture" ? "#ffe09a" : kind === "edge" ? "#a9e179" : "#d5e5c2"} />)}
            {phase>=1 && frame.paths.map((line, index) => <polyline key={index} points={points(line)} fill="none"
                stroke="#f5cd97" strokeWidth={Math.max(pathWidth, scale * pathWidth * 0.65)}
                strokeLinejoin="round" strokeLinecap="round" />)}
            {phase>=1 && frame.conflicts.map((line,i) => <polyline key={i} points={points(line)} stroke="#ff7668"
                strokeWidth={Math.max(pathWidth, scale * pathWidth * 0.65)} fill="none" />)}
            {phase>=1 && frame.entrances.map(([x, y], index) => <circle key={index} cx={x} cy={height - y}
                r={radius * 1.7} fill="#52d8ed" stroke="#152c34" strokeWidth={radius / 2} />)}
            {choices.access!==2 && snapshot?.outline.slice(0,outline.length).map(([x,z],i)=>{
                const [bx,bz]=snapshot.outline[(i+1)%outline.length];
                const left=Math.min(...snapshot.outline.map(p=>p[0])), bottom=Math.min(...snapshot.outline.map(p=>p[1]));
                const line=points([[x-left,z-bottom],[bx-left,bz-bottom]]);
                return <g key={i}>
                    <polyline points={line} fill="none" stroke={edge===i?"#61e9ff":"#ffffff"}
                        strokeOpacity={edge===i ? .65 : .20} strokeWidth={radius*.7} strokeDasharray="2 2"/>
                    <polyline points={line} fill="none" stroke="transparent" strokeWidth={radius*6}
                        style={{cursor:"pointer"}} onClick={()=>selectEdge(i)} />
                </g>;
            })}
        </svg>
        <figcaption>{terrain && <>{terrain.label}<br /></>}{phase===0 ? candidates.filter(c=>c.kind==="sapling").length+" proposed saplings · future paths reserved" : paths.length ? `${phase===1 ? 'Trail layout' : preview.recorded ? 'Recorded fence with proposed gaps' : 'Proposed fence'} · ${entryLabel} in blue · ${pathWidth + 2} m target opening` :
            "No continuous trail fits this outline at the selected width."}<br />{preview.revision === undefined ? "Outline only · terrain and access unverified" :
                `Survey r${preview.revision} · purple access · red marks protected, missing or over ${pathWidth===4?5:15}% trail grade`}
            {reserve && <><br />{preview.clearings.length} clearings · {reserve.lookout ?
                candidates.some(c=>c.id==="lookout") ? "pink lookout" : "no suitable recorded lookout" : "lookout off"}
                {preview.area<2000 ? " · below the 2,000 m² recipe minimum" : ""}</>}
            <br />Preview controls are temporary · routing unverified. <button type="button" onClick={refresh}>Refresh records</button></figcaption>
    </>;
}


// The layer owns the range and default, as in Placemaker DefineControls.
// Only controls with a preview implementation are offered. No prefab picker or construction.
const ranges = {
    park: {treeDensity:[26,0,150,1]},
    natureReserve: {treeDensity:[220,20,450,10],bushDensity:[140,0,400,10],clearings:[2,0,8,1]}
};
function Amount({title,range,value,change}:{title:string;range:number[];value:number;change:(n:number)=>void}) {
    const [initial,min,max,step] = range;
    return <div style={{display:"flex",alignItems:"center",flexWrap:"wrap",margin:"4px 0"}}>
        <span style={{flex:1}}>{title} · {value}</span>
        <button type="button" disabled={value<=min} onClick={()=>change(Math.max(min,value-step))}>−</button>
        <button type="button" disabled={value>=max} onClick={()=>change(Math.min(max,value+step))}>+</button>
        <button type="button" disabled={value===initial} onClick={()=>change(initial)}>Reset</button>
    </div>;
}
function Picks({title,labels,value,onPick}:{title:string;labels:string[];value:number;onPick:(i:number)=>void}) {
    return <div style={{display:"flex",alignItems:"center",flexWrap:"wrap",margin:"4px 0"}}>
        <span>{title} </span>
        {labels.map((name,i)=><button type="button" key={name} aria-pressed={i===value}
            style={{backgroundColor:i===value?"#426959":"#383134",color:"#fff",padding:"4px"}}
            onClick={()=>onPick(i)}>{name}</button>)}
    </div>;
}

export function NatureReservePreview({site}:{site:string}) {
    const [settings,set] = useState<Reserve>(reservePresets.Forest);
    const [layout,changeLayout] = useState(0);
    const [access,changeAccess] = useState(0);
    const presets = Object.keys(reservePresets);
    const sides = ["high","west","east"] as const;
    const limits = ranges.natureReserve;
    const patch = (p:Partial<Reserve>)=>set(old=>({...old,...p}));
    return <section aria-label="Nature Reserve customization">
        <h3>Nature Reserve</h3>
        <p>Preview only · settings stay in this panel. Density targets are limited by available space.</p>
        <Picks title="Habitat" labels={presets} value={presets.findIndex(k=>reservePresets[k]===settings)}
            onPick={i=>set(reservePresets[presets[i]])}/>
        <Amount title="Trees / ha" range={limits.treeDensity} value={settings.trees} change={trees=>patch({trees})}/>
        <Amount title="Shrubs / ha" range={limits.bushDensity} value={settings.bushes} change={bushes=>patch({bushes})}/>
        <Amount title="Clearings" range={limits.clearings} value={settings.clearings} change={clearings=>patch({clearings})}/>
        <Picks title="Lookout" labels={["Off","On"]} value={Number(settings.lookout)} onPick={i=>patch({lookout:!!i})}/>
        {settings.lookout && <Picks title="Highest suitable point" labels={["Anywhere","Left half","Right half"]}
            value={sides.indexOf(settings.side??"high")} onPick={i=>patch({side:sides[i]})}/>}
        <Picks title="Trail layout" labels={["By area","Two loops","Edge"]} value={layout} onPick={changeLayout}/>
        <Picks title="Access" labels={["Standard","Wide","Two gates"]} value={access} onPick={changeAccess}/>
        <figure style={{margin:0}}><MeadowPreview site={site} reserve={settings}
            choices={{layout,access,ground:2,features:2,perimeter:2}}/></figure>
    </section>;
}

export function fitSummary(plan:ReturnType<typeof planMeadow>, choices:Choices, reserve?:Reserve) {
    if (!plan) return "Waiting for site";
    if (reserve && plan.area<2000) return "Below reserve minimum";
    if (plan.revision===undefined) return "Survey needed";
    if (!plan.paths.length) return "No connected trail fits";
    if (plan.entrances.length<(choices.access===2?2:1)) return "Entrance needed";
    if (plan.conflicts.length) return "Review access grade or protection";
    if (reserve) {
        if (reserve.lookout && !plan.candidates.some(c=>c.id==="lookout")) return "Trail fits · no lookout pad";
        if (plan.clearings.length<reserve.clearings) return "Trail fits · fewer clearings";
    } else if (plan.candidates.filter(c=>c.kind==="fixture").length<[2,3,0][choices.features]) {
        return "Trail fits · limited fixture space";
    }
    return "Preview fits terrain";
}

// Template cards study the base preset. The active diagram independently
// reassesses its own edited options. Neither can authorize construction.
export function TemplateFit({site,choices,forest}:{site:string;choices:Choices;forest?:boolean}) {
    const raw=useValue(geometry);
    const quote=useValue(quoteBinding);
    const label=useMemo(()=>{
        try {
            const [key,ring,study]=JSON.parse(raw);
            if(key!==site) return "Waiting for site";
            const reserve=forest?reservePresets.Forest:undefined;
            return fitSummary(planMeadow(ring,choices,applyStudy(study,key,quote).study,reserve),choices,reserve);
        } catch { return "Waiting for site"; }
    },[raw,quote,site,forest,choices.ground,choices.layout,choices.features,choices.access,choices.perimeter]);
    return <>{label}</>;
}
