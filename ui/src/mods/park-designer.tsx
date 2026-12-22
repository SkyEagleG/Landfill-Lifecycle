import reserveArt from "../assets/conversion/template-reserve.jpg";
import solarArt from "../assets/conversion/template-solar.jpg";
import golfArt from "../assets/conversion/template-golf.jpg";
import sportsArt from "../assets/conversion/template-sports.jpg";
import scenicArt from "../assets/conversion/template-scenic.jpg";
import plazaArt from "../assets/conversion/template-plaza.jpg";
import gardenArt from "../assets/conversion/template-garden.jpg";
import playgroundArt from "../assets/conversion/template-playground.jpg";
import monitoringArt from "../assets/conversion/template-monitoring.jpg";
import discArt from "../assets/conversion/template-disc.jpg";
import dogsArt from "../assets/conversion/template-dogs.jpg";
import hikingArt from "../assets/conversion/template-hiking.jpg";
import meadowArt from "../assets/conversion/meadow-park.jpg";
import React,{useEffect,useMemo,useState} from "react";
import {createPortal} from "react-dom";
import {bindValue,useValue,trigger} from "cs2/api";
import gallery from "./landfill-conversion.module.scss";
import {ActionButton,Dropdown} from "./landfill-ui-controls";
import {applyStudy,redistribution} from "./meadow-preview";
import {pairAllowed,recommendFirst,recommendSecond,exposedSides,sideIndex,scanPark,planMeadow,designFrame,finishTick,estimate,phaseTicks,reservePresets,type Point,type Study,type Preview,type GateSite,type GateCheck} from "./meadow-preview-plan";
import s from "./park-designer.module.scss";

import grading from "./landfill-grading-draft.module.scss";

const overlays=[
    ["trees","Trees","#63ce98","Saplings and trees"],
    ["paths","Paths and networks","#d2d9df","Park trails and the existing landfill access marker"],
    ["lights","Lighting","#fff081","Park lamps"],
    ["props","Props","#ff7884","Furnishings and lookout markers"],
    ["fences","Fences","#211915","Perimeter and safety fences"],
    ["other","Other","#ffad60","Shrubs, ground cover and habitat clearings"]
] as const;
type VisibleItems=Record<typeof overlays[number][0],boolean>;
const allItems:VisibleItems={lights:true,trees:true,paths:true,props:true,fences:true,other:true};
function ItemLayers({visible,set}:{visible:VisibleItems;set:React.Dispatch<React.SetStateAction<VisibleItems>>}){
    return <div className={s.items}>
        <div className={s.label}>Item layers</div>
        <ul className={grading.legend}>
            {overlays.map(([id,label,color,help])=><li key={id} data-key="feature" style={{color,opacity:visible[id]?1:.55}}>
                <ActionButton className={grading.mapVisibility} checked={visible[id]} toggle={visible[id]}
                    label={label} tooltip={(visible[id]?"Hide ":"Show ")+help.toLowerCase()+" on the map"}
                    onClick={()=>set(v=>({...v,[id]:!v[id]}))}><span className={s.swatch} style={{backgroundColor:color}}/>{label}</ActionButton>
            </li>)}
        </ul>
    </div>;
}
import {link} from "./terrain-link";
const inspectionBinding=bindValue<string>("landfillLifecycle","parkInspection","");
const feedbackBinding=bindValue<string>("landfillLifecycle","parkFeedback","");
let serial=0;
function readInspection(raw:string,token:string):string[]|undefined{
    try{const value=JSON.parse(raw);if(Array.isArray(value)&&value[0]===token&&["stop","retry","ok"].includes(value[1])&&typeof value[2]==="string")return value;}catch{}
}
const controls=bindValue<string>("landfillLifecycle","parkControls","");
const actionNote=bindValue<string>("landfillLifecycle","parkControlNote","");
const job=bindValue<string>("landfillLifecycle","parkConstruction","");
const lifecycle=bindValue<string>("landfillLifecycle","parkLifecycle","");
type ParkState={readOnly?:boolean;site:string;kind:number;complete:boolean;rebuilding?:boolean;phase:string;elapsed:number;left:number;error:string;draft?:Draft};
export function useParkLifecycle(site:string){
    const value=useValue(lifecycle);
    return useMemo(()=>{try{const state:ParkState=JSON.parse(value);if(state.site===site&&(state.kind===0||state.kind===1))return state;}catch{}},[value,site]);
}
const geo=bindValue<string>("landfillLifecycle","meadowPreviewGeometry","");
const quote=bindValue<string>("landfillLifecycle","parkStudyResult","");
const art=[meadowArt,reserveArt,solarArt,golfArt,sportsArt,scenicArt,plazaArt,gardenArt,playgroundArt,monitoringArt,discArt,dogsArt,hikingArt];
const names=["Meadow Park","Nature Reserve"];
const catalog=[...names,"Solar Facility","Golf Course Park","Sports Fields Park","Scenic Hill Park","Plaza","Garden","Playground","Environmental Monitoring Facility","Disc Golf Course","Dog Park","Hiking Trail Park","","",""];
// Preliminary screening only. Layout, route and safety checks still run in the designer.
export function screenTerrain(study:Study){
    const [sx,sy,sz]=study[1];
    const good=study[3].filter(c=>!c[3]&&Number.isFinite(c[2]));
    const cells=new Map(good.map(c=>[c[0]+":"+c[1],c[2]/sy]));
    let lo=Infinity,hi=-Infinity,hill=false,flat=true;
    const dx=Math.ceil(20*sx),dz=Math.ceil(20*sz);
    for(const [x,z,v] of good){
        const y=v/sy;
        lo=Math.min(lo,y);hi=Math.max(hi,y);
        let lower=0;
        for(const [u,w] of [[1,0],[-1,0],[0,1],[0,-1]]){
            const n=cells.get((x+u)+":"+(z+w));
            if(n!==undefined&&Math.abs(y-n)>.02*Math.hypot(u/sx,w/sz))flat=false;
            const r=cells.get((x+u*dx)+":"+(z+w*dz));
            if(r!==undefined&&y-r>=2)lower++;
        }
        if(lower>=3)hill=true;
    }
    return {usable:good.length>0,flat:flat&&good.length>=9&&hi-lo<=.25,hill};
}
export function requirement(i:number,t:ReturnType<typeof screenTerrain>|undefined,area:number){
    if(!t)return "Awaiting terrain survey";
    if(!t.usable)return "No usable ground";
    if(i===1&&area<2000)return "Needs 2,000 m²";
    if(i===5&&!t.hill)return "Needs a hill";
    if(i===6&&!t.flat)return "Needs flat ground";
    return "";
}
const terrainNames=["Recorded","Fill Low","Rolling hills","Fill Low Flat"];
const layers=["Plan","Before grading","After grading","After capping","Proposed surface","Cap thickness","Fill above cap","Before proposal","Added soil"];
const gradeHelp=[
    "Keep the recorded surface without adding soil.",
    "Raise low areas while protecting mound tops and flat pads.",
    "Add gentle hills where the recorded surface allows.",
    "Raise eligible lows toward the highest usable summit. Protected pads, boundaries and slope limits may keep parts lower."
];
function GradingOptions({mode,select,disabled=false,details}:{mode:number;select:(m:number)=>void;disabled?:boolean;details?:React.ReactNode}){
    return <Dropdown label={"Conversion grading · "+terrainNames[mode]} disabled={disabled}
        tooltip={disabled?"Complete the cap survey first.":"Choose a surface for this template preview."}>
        <div className={s.note}>Recorded uses the existing cap and supports construction. Other choices are soil studies only. Select Proposed surface or Added soil to compare them.</div>
        <div className={gallery.options}>
            {terrainNames.map((name,i)=><ActionButton key={name} toggle={mode===i} tooltip={gradeHelp[i]}
                onClick={()=>select(i)}>{name}</ActionButton>)}
        </div>
        <div className={s.note}>{gradeHelp[mode]}</div>
        {details}
    </Dropdown>;
}
const habitats=Object.keys(reservePresets);
const pathStyles=["Loop","Two loops","Edge walk"];
const routes=["Exterior","Move to crest","Exterior + safety"];
const fenceFor=(kind:number)=>kind===1?"Low nature fence":"Low city park fence";
type Draft={lighting?:number;kind:number;route:number;style:number;mode:number;habitat:number;trees:number;shrubs:number;clearings:number;wide:boolean;count:number;
    customPair?:boolean;gates:string[];uses:Record<string,number>;targets:Record<string,number>;layout:number;surface:number;features:number;side:number;edgePlanting:number};
type Saved={soil:number;draft:Draft;plan:Preview;study:Study;source:string};
// Small per-site session memory. Never serialize height samples or city entities.
const uses=["Gap only","Trail opening","Marked entrance and trail"];
const destinations=["Road sidewalk","External path"];
const purpose=(d:Draft,id:string)=>d.uses[id]??(d.kind?1:2);
const target=(d:Draft,id:string)=>d.targets[id]??d.kind;
const description=(d:Draft,id:string)=>"Opening "+(d.gates.indexOf(id)+1)+" / "+uses[purpose(d,id)]+" / "+destinations[target(d,id)];
// A survey lane, fence cut or nearby road is never evidence of a native attachment.
function accessWarning(d:Draft,plan:Preview,id:string){
    const gap=plan.gaps.find(g=>g.id===id);
    if(!gap)return "Opening unavailable. Choose another point.";
    const inner=purpose(d,id)!==0&&!plan.entrances.includes(gap.at);
    return "Outside connection not verified. "+(inner?"No internal trail. ":"")+"After building, connect this opening to "+(target(d,id)?"a public path.":"a road sidewalk.");
}
const gapDrafts=new Map<string,{revision:number;draft:Draft}>();
const fresh=(kind:number):Draft=>({kind,lighting:kind?0:1,route:kind?2:0,style:0,mode:0,habitat:0,trees:kind?260:26,shrubs:120,clearings:2,wide:false,
    count:1,customPair:false,gates:[],uses:{},targets:{},layout:0,surface:2,features:kind?0:1,side:0,edgePlanting:0});
const placement=new WeakMap<Preview,{ready:boolean;hasPad:boolean;lookout:boolean}>();
function alternatives(d:Draft,sites:GateSite[]){
    // Keep a player's selected entrance first. Only defaults may move it.
    const ids=[...new Set([...d.gates,...sites.filter(s=>s.route.length).map(s=>s.id)])];
    return ids.flatMap(id=>[...new Set([d.layout,0,1,2])].map(layout=>({...d,gates:[id],layout})));
}
function build(ring:Point[],study:Study,d:Draft,sites:GateSite[]) {
    const reserve=d.kind?{trees:d.trees,bushes:d.shrubs,clearings:d.clearings,lookout:d.features===0,
        side:(["high","west","east"] as const)[d.side]}:undefined;
    const plan=planMeadow(ring,{layout:d.layout,ground:d.kind?2:d.habitat,features:d.features,access:d.count===2?2:0,
        perimeter:d.edgePlanting},study,reserve,false,d.trees,-1,d.gates,d.wide,sites,d.uses,!!d.customPair);
    if(plan){
        const placed=link("",ring,study,d,plan);
        placement.set(plan,{ready:placed.ready,hasPad:placed.pads.length===1,lookout:placed.items.some(item=>item[0]==="lookout")});
        plan.lights=placed.lights;
        if(placed.ready&&d.mode===0&&!d.wide){
            // Preview only plants that survive pad, bench and lighting clearance.
            const ids=new Set(placed.items.map(item=>item[0]));
            plan.candidates=plan.candidates.filter(c=>c.kind==="fixture"||ids.has(c.id));
        }
    }
    return plan;
}
const hints:Record<string,string>={
 "Forest":"Balanced woodland. Start with 260 trees and 120 shrubs per hectare, two clearings and a lookout if it fits.",
 "Heath":"Open scrub. Start with 20 trees and 340 shrubs per hectare, three clearings and a lookout if it fits.",
 "Wildwood":"Dense woodland. Start with 380 trees and 200 shrubs per hectare, one clearing and no lookout.",
 "Exterior":"Keep the current perimeter around the base of the hill.",
 "Move to crest":"Plan a fence above steep banks instead of along the foot. This preference does not move the recorded fence during a park build.",
 "Exterior + safety":"Plan extra protection at steep drops while keeping the outer fence. Building a park keeps existing safety panels.",
 "2 m walk / 4 m gap":"Buildable paved walk. The survey checks a four-metre opening and a maximum approach grade of 15%.",
 "4 m walk / 6 m gap":"Preview only. A wider path needs a six-metre opening and a maximum grade of 5%.",
 "One":"Choose one internal trail leading to the perimeter.",
 "Two (manual)":"Choose two openings. Each needs its own connected trail for construction.",
 "Different sides":"Choose two different sides at least 60 m apart.",
 "Custom spacing":"Choose points at least 40 m apart, including on the same side.",
 "Loop":"Try a continuous circuit inside the cap.",
 "Two loops":"Try two connected circuits where space allows.",
 "Edge walk":"Route the walk near the outside of the usable ground.",
 "Anywhere":"Compare all eligible locations beside trails. Choose the highest sampled ground.",
 "West":"Search only the western half of the site.",
 "East":"Search only the eastern half of the site.",
 "Include":"Add the lookout if a clear, suitable position beside a trail is available.",
 "Skip":"Omit the lookout and check trail layouts using the chosen entrance.",
 "Entrances only":"Plan lamps at suitable entrances only.",
 "Spaced (32 m)":"Place lights at least 32 m apart along suitable trails.",
 "Frequent (16 m)":"Place lights at least 16 m apart along suitable trails.",
 "Plan":"Show the layout without terrain shading.",
 "Before grading":"Ground elevation before the waste mound was graded.",
 "After grading":"Elevation of the graded ground before the cap.",
 "After capping":"Elevation at the top of the finished cap.",
 "Proposed surface":"Show the height of the selected grading proposal.",
 "Cap thickness":"Height added between grading and capping.",
 "Fill above cap":"Show the depth of soil above the finished cap.",
 "Before proposal":"Compare the current surface with the proposed surface.",
 "Added soil":"Show only the extra fill in this proposal.",
 "Detailed map":"Open a larger map. Scroll to zoom and drag to pan.",
 "Back to designer":"Return to the current step without losing choices.",
 "Reset template":"Review a reset of this draft to template defaults.",
 "Reset draft":"Discard these edits and restore the template defaults.",
 "Keep editing":"Return to the draft without resetting.",
 "Keep choices":"Cancel this change and keep current selections.",
 "Apply change":"Accept the change and review the affected steps again.",
 "Cancel":"Close without saving new changes. A remembered draft remains available.",
 "Back":"Return to the previous step.",
 "Next":"Continue with these choices. This does not start construction.",
 "Save plan":"Keep this plan for the selected landfill in this session. Confirm Build separately.",
 "Simulate construction phase":"Preview the stages on the map without building or spending city funds.",
 "Pause":"Freeze the construction preview where it is.",
 "Continue construction simulation":"Resume the map preview from the paused stage.",
 "Stop":"End the simulation and display the finished design.",
 "Overview":"Show the whole perimeter and all surveyed points.",
 "Previous side":"Inspect the preceding perimeter section.",
 "Next side":"Inspect the following perimeter section.",
 "Change access options":"Return to Access to change width, spacing or opening count. A width change requires a new scan.",
 "Remember draft":"Keep this entire draft, including entrances, for Customize on this site during this session. Nothing is built.",
 "Forget draft":"Clear the remembered copy. Keep editing this draft and leave any saved plan intact.",
 "Remove opening":"Remove this point from the working draft only. The remembered copy is unchanged.",
 "Wildflowers":"Preview a flowering meadow with planting around the walks.",
 "Mown meadow":"Preview shorter managed grass around the walking routes.",
 "Mixed grass":"Preview varied grass cover.",
 "Open":"Keep the boundary open without an extra band of planting.",
 "Hedge":"Plan shrubs along the boundary.",
 "Woodland":"Plan tree cover along the boundary.",
 "Decks":"Try to fit deck sites beside the walk.",
 "Benches":"Plan seats at suitable locations along paths.",
 "Fit map":"Reset the zoom and center the full plan.",
 "Zoom in":"Enlarge the map around the center.",
 "Zoom out":"Show a wider area around the center."
};
function tipFor(text:string){
 return hints[text]||(/^\d+\. /.test(text)?"Review "+text.replace(/^\d+\. /,"")+". During customization, finish earlier steps first.":"Select "+text+".");
}
function HelpBubble(){
 const [info,set]=useState<{x:number;y:number;text:string}>();
 useEffect(()=>{
   let last:Element|null=null;
   const show=(e:MouseEvent|FocusEvent)=>{
      const b=e.target instanceof Element?e.target.closest("button"):null;
      if(b===last)return;
      last=b;
      if(!b||!b.closest('[aria-label="Park configuration"]')){set(undefined);return;}
      const rect=b.getBoundingClientRect();
      const label=b.textContent?.trim()||"";
      set({x:Math.max(8,Math.min(rect.left,window.innerWidth-380)),y:rect.bottom<window.innerHeight-155?rect.bottom+6:Math.max(5,rect.top-122),
       text:b.getAttribute("data-tip")||b.getAttribute("title")||b.getAttribute("aria-label")||tipFor(label)});
   };
   const clear=()=>{last=null;set(undefined)};
   document.addEventListener("mouseover",show,true);document.addEventListener("focusin",show,true);
   document.addEventListener("mousedown",clear,true);document.addEventListener("wheel",clear,true);
   return ()=>{document.removeEventListener("mouseover",show,true);document.removeEventListener("focusin",show,true);document.removeEventListener("mousedown",clear,true);document.removeEventListener("wheel",clear,true)};
 },[]);
 return info?<div role="tooltip" className={s.help} style={{left:info.x,top:info.y}}>{info.text}</div>:null;
}
function Choices({title,items,value,choose,disabled=[]}:{title:string;items:string[][];value:number;choose:(i:number)=>void;disabled?:boolean[]}){
 return <div role="radiogroup" aria-label={title}><div className={s.label}>{title}</div>
 {items.map(([name,help],i)=><button key={name} className={s.choice} role="radio" aria-checked={value===i} disabled={disabled[i]} data-tip={help} onClick={()=>choose(i)}>
 <span className={s.dot} style={{backgroundColor:value===i?"#a7e4bd":"transparent"}}/><span className={s.choiceText}><span>{name}</span><span className={s.choiceHelp}>{help}</span></span></button>)}</div>;
}
function zoomBox(box:string,k:number,fx=.5,fy=.5){
 const [x,y,w,h]=box.split(" ").map(Number);
 return [x+w*fx*(1-1/k),y+h*fy*(1-1/k),w/k,h/k].join(" ");
}
function DetailMap({box,children}:{box:string;children:React.ReactNode}){
 const [view,set]=useState(box);
 const drag=React.useRef<{x:number;y:number;unit:number;start:number[];moved:boolean}>();
 const base=box.split(" ").map(Number)[2], scale=base/Number(view.split(" ")[2]);
 const zoomBy=(k:number,fx=.5,fy=.5)=>set(old=>{
   const ratio=base/Number(old.split(" ")[2]);
   return zoomBox(old,Math.max(1,Math.min(64,ratio*k))/ratio,fx,fy);
 });
 return <div className={s.viewport} onMouseLeave={()=>{drag.current=undefined}}>
 <svg role="img" aria-label="Detailed park map" viewBox={view} preserveAspectRatio="xMidYMid meet"
 style={{width:"100%",height:"100%",backgroundColor:"#101d23"}}
 onWheel={e=>{
   e.stopPropagation();e.preventDefault();
   const r=e.currentTarget.getBoundingClientRect(),v=view.split(" ").map(Number),u=Math.max(v[2]/r.width,v[3]/r.height);
   zoomBy(Math.exp(-e.deltaY*.0015),.5+(e.clientX-r.left-r.width/2)*u/v[2],.5+(e.clientY-r.top-r.height/2)*u/v[3]);
 }}
 onMouseDown={e=>{
   if(e.button!==0)return;
   const r=e.currentTarget.getBoundingClientRect(),start=view.split(" ").map(Number);
   drag.current={x:e.clientX,y:e.clientY,start,unit:Math.max(start[2]/r.width,start[3]/r.height),moved:false};
 }}
 onMouseMove={e=>{
   const a=drag.current;if(!a||!(e.buttons&1))return;
   const dx=e.clientX-a.x,dy=e.clientY-a.y;
   if(!a.moved&&Math.hypot(dx,dy)<4)return;
   a.moved=true;const [x,y,w,h]=a.start;
   set([x-dx*a.unit,y-dy*a.unit,w,h].join(" "));
 }}
 onClickCapture={e=>{if(drag.current?.moved)e.stopPropagation();drag.current=undefined}}>
 {children}</svg>
 <div className={s.zoomControls}><button data-tip={hints["Zoom out"]} onClick={()=>zoomBy(1/1.35)}>−</button>
 <span>{Math.round(scale*100)}%</span><button data-tip={hints["Zoom in"]} onClick={()=>zoomBy(1.35)}>+</button>
 <button onClick={()=>set(box)}>Fit map</button><span>Scroll to zoom · Drag to pan</span></div></div>
}
function Buttons({label,items,index,select,disabled=[]}:{label:string;items:string[];index:number;select:(i:number)=>void;disabled?:boolean[]}){
    return <div className={s.group}>
        {label && <div className={s.label}>{label}</div>}
        <div className={s.row}>{items.map((name,i)=><button type="button" key={i} disabled={disabled[i]} data-tip={name==="None"?"Do not add "+label.toLowerCase()+".":hints[name]||label+" · "+name}
            className={index===i?s.chosen:s.normal} onClick={()=>select(i)}>{name}</button>)}</div>
    </div>;
}
function Amount({label,value,step,min,max,change}:{label:string;value:number;step:number;min:number;max:number;change:(n:number)=>void}){
    return <div className={s.amount}><span>{label}</span><button data-tip={"Decrease "+label.toLowerCase()+" by "+step+". Minimum "+min+"."} disabled={value<=min} onClick={()=>change(Math.max(min,value-step))}>-</button>
        <b>{value}</b><button data-tip={"Increase "+label.toLowerCase()+" by "+step+". Maximum "+max+"."} disabled={value>=max} onClick={()=>change(Math.min(max,value+step))}>+</button></div>;
}
const dist=(a:Point,b:Point)=>Math.hypot(a[0]-b[0],a[1]-b[1]);
const sideCache=new WeakMap<Preview,ReturnType<typeof exposedSides>>();
function sideGroups(ring:Point[],plan:Preview){
    let groups=sideCache.get(plan);
    if(!groups){
        const raw=dist(ring[0],ring[ring.length-1])===0?ring.slice(0,-1):ring;
        const ox=Math.min(...raw.map(p=>p[0])),oz=Math.min(...raw.map(p=>p[1]));
        groups=exposedSides(raw.map(([x,z]):Point=>[x-ox,z-oz]),plan.oldRails,plan.surfaces);
        sideCache.set(plan,groups);
    }
    return groups;
}
function MapView({ring,study,plan,d,layer,edge,sites,visible=allItems,tiny=false,large=false,small=false,tick=finishTick,select,focus}:
    {ring:Point[];study:Study;plan:Preview;d:Draft;layer:number;edge:number;sites:GateSite[];visible?:VisibleItems;tiny?:boolean;large?:boolean;small?:boolean;tick?:number;focus?:(edge:number)=>void;select?:(g:GateSite)=>void}) {
    const snapshot={study,outline:ring};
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
        if (!delta) for (const c of levels) {
            scaleLow=Math.min(scaleLow,c[2],c[4],c[5],c[6],c[7]??c[2]);
            scaleHigh=Math.max(scaleHigh,c[2],c[4],c[5],c[6],c[7]??c[2]);
        }
        const colors = ["#193463","#285579","#327b90","#339998","#67b89a","#accc98","#e3d691","#ffeebd"];
        const runs=colors.map(()=> "");
        for(const c of levels) {
            const k=Math.floor(7*(value(c)-scaleLow)/Math.max(1,scaleHigh-scaleLow));
            runs[k]+="M"+c[0]+" "+c[1]+"h1v1h-1Z";
        }
        const m=(n:number)=>(n/sy-zero).toFixed(1)+" m";
        return {colors,label:m(low)+" to "+m(high),min:m(scaleLow),max:m(scaleHigh),
            graphic:<g transform={`translate(${-ox-left-.5/sx} ${plan.height+oz+bottom+.5/sz}) scale(${1/sx} ${-1/sz})`}>
                {runs.map((v,i)=>v&&<path key={i} d={v} fill={colors[i]}/>)}</g>};
    },[study,ring,layer,plan.height]);
    const {height:h,width:w}=plan;
    const frame=useMemo(()=>designFrame(plan,tick,d.kind),[plan,tick,d.kind]);
    const segments=useMemo(()=>{
        const raw=dist(ring[0],ring[ring.length-1])===0?ring.slice(0,-1):ring;
        const ox=Math.min(...raw.map(p=>p[0])),oz=Math.min(...raw.map(p=>p[1]));
        const local=raw.map(([x,z]):Point=>[x-ox,z-oz]);
        return local.map((a,i)=>[a,local[(i+1)%local.length]]);
    },[ring]);
    const faces=useMemo(()=>focus?sideGroups(ring,plan):[],[segments,plan,!!focus]); const outlines=useMemo(()=>faces.map(f=>f.lines),[faces]); const bounds=useMemo(()=>{
        let x=0,z=0,X=w,Z=h;
        for(const list of [plan.fence,plan.shoulders,plan.access])for(const line of list)for(const p of line){
            x=Math.min(x,p[0]);X=Math.max(X,p[0]);z=Math.min(z,p[1]);Z=Math.max(Z,p[1]);
        }
        if(edge>=0&&outlines[edge]){
            const pts=(outlines[edge]?.flat()??[]).concat(sites.map(g=>g.at)); if(!pts.length)pts.push(...segments[edge]);
            x=Math.min(...pts.map(p=>p[0]))-35;X=Math.max(...pts.map(p=>p[0]))+35;
            z=Math.min(...pts.map(p=>p[1]))-35;Z=Math.max(...pts.map(p=>p[1]))+35;
        }
        const span=Math.max(X-x,Z-z);
        const pad=span*.045;
        return {box:[x-pad,h-Z-pad,X-x+2*pad,Z-z+2*pad].join(" "),unit:span/(tiny?98:small?215:465)};
    },[plan,edge,sites,segments,outlines]);
    const u=bounds.unit;
    const pt=(p:Point)=>p[0]+","+(h-p[1]);
    const data=(lines:Point[][])=>lines.map(line=>"M"+line.map(pt).join("L")).join("");
    const fence=useMemo(()=>data(plan.fence),[plan]);
    const access=useMemo(()=>{
        const points=plan.access.flat();
        if(!points.length)return;
        const center=points.reduce(([x,y],[a,b])=>[x+a/points.length,y+b/points.length] as Point,[0,0] as Point);
        return points.reduce((a,b)=>dist(a,center)<dist(b,center)?a:b);
    },[plan]);
    const path=data(frame.paths);
    // Batch point symbols so changing layer visibility does not remount hundreds of circles.
    const symbols=useMemo(()=>{
        const cloud=(tree:boolean)=>frame.candidates.filter(c=>c.kind!=="fixture"&&(c.kind==="sapling")===tree)
            .map(c=>"M"+pt(c.point)+"h0.01").join("");
        return {
            cover:<path d={cloud(false)} stroke="#ffad60" strokeWidth={Math.min(2.4,2*u)} strokeLinecap="round" opacity={.75} fill="none"/>,
            trees:<path d={cloud(true)} stroke="#63ce98" strokeWidth={Math.min(4,3.4*u)} strokeLinecap="round" fill="none"/>
        };
    },[frame,h,u]);
    const graphic=<>
            <polygon points={plan.outline.map(pt).join(" ")} fill={d.kind?"#305247":["#536439","#64754b","#45644c"][d.habitat]}/>
            {terrain?.graphic}
            <polygon points={plan.outline.map(pt).join(" ")} stroke="#d0e0ed" strokeWidth={u*.75} fill="none" strokeDasharray={u*4+" "+u*4}/>
            {visible.paths&&access&&<g pointerEvents="none" transform={"translate("+access[0]+" "+(h-access[1])+") scale("+u+")"}>
                <title>Landfill access area. This marker summarizes existing lanes, not a new park path.</title>
                <circle r="11" fill="#192c38" stroke="#d2d9df" strokeWidth="1.4"/>
                <path d="M-6 6V-3L0-8L6-3V6H2V0H-2V6Z" fill="#d2d9df"/>
            </g>}
            {visible.other&&symbols.cover}
            {visible.trees&&symbols.trees}
            {visible.other&&plan.clearings.map(([x,z],i)=><circle key={i} cx={x} cy={h-z} r={9} stroke="#f0db86" strokeWidth={u} fill="#90ae5b"/>)}
            {visible.paths&&path&&<><path d={path} stroke="#26252a" strokeWidth={Math.max(plan.pathWidth,u*4)} fill="none" strokeLinejoin="round"/>
                <path d={path} stroke={"#d2d9df"} strokeWidth={Math.max(plan.pathWidth*.8,u*2)} fill="none"/></>}
            {visible.fences&&frame.fence.length>0&&<><path d={tick>=finishTick?fence:data(frame.fence)} stroke="#d5c6ad" strokeWidth={u*3.2} fill="none"/><path d={tick>=finishTick?fence:data(frame.fence)} stroke={tick<3*phaseTicks?"#acb3c1":"#211915"} strokeWidth={u*(tick<3*phaseTicks?2.6:1.6)} fill="none"/></>}
            {visible.fences&&plan.guards.length>0&&<path d={data(plan.guards)} stroke="#ffc649" strokeWidth={u*2} fill="none"/>}
            {frame.conflicts.length>0&&<path d={data(frame.conflicts)} stroke="#ff645b" strokeWidth={3*u} fill="none"/>}
            {visible.lights&&frame.lights.map(([x,z],i)=><circle key={"lamp"+i} cx={x} cy={h-z} r={u*3} stroke="#634b23" strokeWidth={u} fill="#fff081"/>)}
            {visible.props&&frame.candidates.filter(c=>c.kind==="fixture").map(c=><circle key={c.id} cx={c.point[0]} cy={h-c.point[1]}
                r={u*4} fill={c.id==="lookout"?"#ff90d2":"#ff7884"} stroke="#312b34" strokeWidth={u}/>)}
            {tick>=4*phaseTicks&&plan.gaps.map(g=><circle key={"gap"+g.id} cx={g.at[0]} cy={h-g.at[1]} r={u*5} fill="none" stroke="#ffb758" strokeWidth={u*1.4}/>)}
            {(tick>=4*phaseTicks?plan.gaps.filter(g=>purpose(d,g.id)!==1).map(g=>g.at):[]).map(([x,y],i)=><circle key={i} cx={x} cy={h-y} r={5*u} fill="#57aaff" stroke="#102b38" strokeWidth={u*1.5}/>)}
            {focus&&outlines.map((lines,i)=>{
                if(!lines.length)return null;
                const mark=lines[Math.floor(lines.length/2)][0];
                const rail=data(lines);
                return <g key={"edge"+i} onClick={()=>focus(i)}>
                    <path d={rail} fill="none" stroke={i===edge?"#ffc443":"#9bd6eb"} strokeWidth={u*(i===edge?4:1)} strokeLinecap="round"/>
                    <path d={rail} fill="none" stroke="rgba(255,255,255,0.01)" strokeWidth={u*12}/>
                    {(i===edge||edge<0&&lines.length>5)&&<text x={mark[0]-12*u} y={h-mark[1]-6*u} fill="#fff" stroke="#112435" strokeWidth={u*.35} fontSize={u*14}>{i+1}</text>}
                </g>;
            })}




            {sites.map((g,i)=><g key={g.id} onClick={()=>select?.(g)}>
                <circle cx={g.at[0]} cy={h-g.at[1]} r={u*(edge<0?3:6)} stroke="#092730" strokeWidth={u}
                    fill={d.gates.includes(g.id)?"#ffb758":g.route.length?"#60ecff":"#ffd6aa"}/>
                {edge>=0&&<text x={g.at[0]+u*7} y={h-g.at[1]-u*5} fill="#fff" fontSize={u*11}>{i+1}</text>}
            </g>)}
            {!tiny&&tick>=4*phaseTicks&&plan.gaps.map(g=><g key={"alert"+g.id} onClick={focus?()=>focus(sideIndex(faces,g)):undefined}
                transform={"translate("+(g.at[0]+10*u)+" "+(h-g.at[1]-11*u)+") scale("+u+")"}>
                <title>{accessWarning(d,plan,g.id)}</title>
                <path d="M0 -8L8 6H-8Z" fill="#ffb53d" stroke="#38220c" strokeWidth={1.3}/>
                <path d="M0 -3V1M0 3V4" stroke="#241600" strokeWidth={2}/>
            </g>)}
        </>;
    return <div className={s.chart} style={large?{flex:1,minHeight:0}:undefined}>
        {large?<DetailMap box={bounds.box} key={bounds.box} >{graphic}</DetailMap>:<svg role="img" aria-label="Park design and recorded perimeter" viewBox={bounds.box} preserveAspectRatio="xMidYMid meet"
            style={{width:"100%",height:tiny?"62px":small?"205px":"44vh",backgroundColor:"#101d23"}}>{graphic}</svg>}
        {!small&&terrain&&<div className={s.legend}><span>{terrain.min}</span>
            {terrain.colors.map(color=><div key={color} style={{backgroundColor:color,width:"19px",height:"10px"}}/>)}
            <span>{terrain.max}</span><b>{layers[layer]+" range "+terrain.label}</b></div>}
    </div>;
}

const phases=[["Paths and entrances","Planted trees","Remove old fence","Install replacement","Lighting","Furnishings"],
    ["Habitat and saplings","Woodland trails","Remove old fence","Install replacement","Lighting","Lookout and benches"]];
function optionValues(d:Draft){
    return [terrainNames[d.mode],routes[d.route],fenceFor(d.kind),d.kind?habitats[d.habitat]:["Wildflowers","Mown meadow","Mixed grass"][d.habitat],
        d.count+" gate"+(d.count===2?"s":""),pathStyles[d.layout],"Paved",["None","Entrances only","Spaced (32 m)","Frequent (16 m)"][d.lighting??0]];
}
function summary(d:Draft){return optionValues(d).join("  /  ");}
const optionLabels=["Terrain","Fence location","Fence type","Habitat","Entrances","Layout","Built path","Lighting"];
// Invalidate reviewed decisions only when their inputs actually change.
export function revision(d:Draft,p:Partial<Draft>,step:number,through:number){
    const changed=(key:keyof Draft)=>key in p&&JSON.stringify(d[key])!==JSON.stringify(p[key]);
    const rescan=changed("wide")||changed("mode");
    const next={...d,...p};
    if(rescan)Object.assign(next,{gates:[],targets:{},uses:{}});
    const review=d.kind?8:7;
    const from=rescan?3:changed("count")||changed("customPair")?3:
        changed("gates")||changed("uses")?4:changed("layout")?5:changed("side")||changed("features")?review-2:
        changed("habitat")&&d.kind?5:review;
    const loss=rescan&&d.gates.length>0||next.gates.length<d.gates.length&&(step<3||changed("customPair"));
    const lock=Math.min(through,Math.max(step,from-1));
    return {next,lock,loss,warn:loss||lock<through,changed:(Object.keys(p) as (keyof Draft)[]).some(changed)};
}
type ParkScan={study:Study;wide:boolean;check:GateCheck;sites:GateSite[];coarse:boolean};
// Only recorded terrain may be reused. Match the whole survey, including rails,
// protections, outline and heights. Never cache construction approval.
const recentRoutes:{site:string;source:string;result:ParkScan}[]=[];
export function ParkDesigner({site,open,show,post=false}:{site:string;open:boolean;show:(v:boolean)=>void;post?:boolean}){
    const state=useParkLifecycle(site);
    const finished=!!state?.complete, editing=post&&finished&&!state?.readOnly, locked=!!state&&!editing;
    useEffect(()=>{
        if(state&&!finished)document.querySelector("[data-park-progress]")?.scrollIntoView?.({block:"center"});
    },[site,finished,!!state]);
    const [demolish,askRemove]=useState(false);
    const [skipReview,direct]=useState(false);
    const status=useValue(job);
    const control=useValue(controls),controlError=useValue(actionNote);
    const [confirmAbort,setAbort]=useState(false);
    const action=(name:string)=>{setAbort(false);trigger("landfillLifecycle","parkAction",site,name);};
    useEffect(()=>setAbort(false),[site,state?.complete]);
    const [reviewAll,setReviewAll]=useState(false);
    const [backoff,setBackoff]=useState(0);
    const [round,setRound]=useState(0);
    const [sourceSite,startSite]=useState("");
    const inspection=useValue(inspectionBinding),feedback=useValue(feedbackBinding);
    const [checking,setChecking]=useState<{token:string;draft:Draft;source:string}>();
    const [detailed,setDetailed]=useState(false);
    const [sending,send]=useState(false);
    const [noticeBuild,notifyBuild]=useState("");
    useEffect(()=>{if(!sending)return;
        if(state&&!state.complete||status.startsWith("City paused")||feedback||status.startsWith("Build did not start")){
            send(false);notifyBuild("");return;
        }
        const wait=window.setTimeout(()=>{send(false);notifyBuild("No confirmation from the game. Check the park status before retrying.");},12000);
        return ()=>window.clearTimeout(wait);
    },[sending,status,feedback,state?.phase]);
    useEffect(()=>{send(false);notifyBuild("");},[site,state?.kind]);

    const hasBuildStatus=!!status&&!status.startsWith("Ready ");
    
    const raw=useValue(geo),response=useValue(quote);
    const [draft,setDraft]=useState<Draft>(()=>fresh(0));
    const d=draft;
    const [saved,store]=useState<(Saved|undefined)[]>([]);
    const [browse,choose]=useState(state?.kind??0);
    const kind=post&&state?state.kind:browse;
    const [gradeProposal,propose]=useState<number>();
    const [grades,setGrades]=useState<Record<number,{source:string;mode:number}>>({});
    function grade(k:number,mode:number){
        confirmAction(null);
        setGrades(old=>({...old,[k]:{source:raw,mode}}));
    }
    const [chosen,selectPlan]=useState<Saved>();
    const [pending,confirmAction]=useState<"reset"|"select"|"defaults"|null>(null);
    useEffect(()=>{confirmAction(null);},[site,kind,raw,open]);
    function approve(){
        if(pending==="defaults") edit(d.kind,true);
        if(pending==="select"&&selected)selectPlan(selected);
        if(pending==="reset"){
            gapDrafts.delete(site+"#"+kind);
            grade(kind,0);
            store(prev=>prev.map((v,i)=>i===kind?undefined:v));
            if(chosen?.draft.kind===kind)selectPlan(undefined);
        }
        confirmAction(null);
    }
    const [step,go]=useState(0);
    const [lookoutOK,allowLookout]=useState(false);
    const [through,unlock]=useState(0);
    const [warning,warn]=useState<ReturnType<typeof revision>>();
    const [quick,auto]=useState(false);
    useEffect(()=>{if(!open){auto(false);direct(false);setBackoff(0);warn(undefined);}},[open]);
    useEffect(()=>{
        unlock(0);go(0);warn(undefined);setChecking(undefined);
        if(skipReview&&open&&sourceSite===site){
            attempt(0);fail("");setBackoff(0);setDetailed(false);setScan(undefined);draw(undefined);
            setDraft(fresh(kind));auto(true);explain("Survey changed. Checking the new surface with a fresh quick scan.");return;
        }
        if(skipReview&&sourceSite!==site){show(false);direct(false);}
        auto(false);
    },[site,raw]);
    const [layer,shade]=useState(0); const [detail,setDetail]=useState(false);
    const [edge,zoom]=useState(-1);
    const [,markGaps]=useState<string>("");
    const [items,setItems]=useState<VisibleItems>(allItems);
    const [tick,seek]=useState(finishTick);
    const [playing,play]=useState(false);
    const [retry,attempt]=useState(0);
    const [skipFit,fitSkip]=useState(false);
    const [adjustment,explain]=useState("");
    const [elapsed,seconds]=useState(0);
    const [progress,report]=useState<number|string>("0%");
    const [error,fail]=useState("");
    const [scan,setScan]=useState<ParkScan>();
    const [shown,draw]=useState<{draft:Draft;study:Study;plan:Preview}>();
    const request=(mode:number)=>trigger("landfillLifecycle","studyParkShape",site,[0,2,4,30][mode]);
    useEffect(()=>{
        if(!site)return;
        const refresh=()=>trigger("landfillLifecycle","readMeadowPreview",site);
        refresh();
        if(!open||state||skipReview)return;
        let timer:number;
        const next=()=>{refresh();timer=window.setTimeout(next,8000);};
        timer=window.setTimeout(next,8000);
        return ()=>window.clearTimeout(timer);
    },[site,open,!!state]);
    const data=useMemo(()=>{
        try {
            const [key,ring,study]=JSON.parse(raw);
            if(site===key && Array.isArray(ring) && ring.length>=3 && study?.[3]?.length)
                return {ring:ring as Point[],study:study as Study};
        } catch {}
    },[site,raw]);
    const selected=saved[kind]?.source===raw?saved[kind]:undefined;
    useEffect(()=>{selectPlan(old=>!open&&old===selected?old:undefined);confirmAction(null);propose(undefined);askRemove(false);},[selected,open,kind,site,raw]);
    const stored=gapDrafts.get(site+"#"+kind);
    const memory=editing?(selected?.draft??state?.draft):stored&&stored.revision===data?.study[0]?stored.draft:undefined;
    const mainMode=editing?0:grades[kind]?.source===raw?grades[kind].mode:memory?.mode??selected?.draft.mode??0;
    const mode=open?d.mode:mainMode;
    // Only one terrain study can run at once. Retry a superseded request after the worker clears.
    useEffect(()=>{
        if(!data)return;
        if(!mode){request(0);return;}
        const matching=()=>{try{const [key,shape]=JSON.parse(response);return key===site&&shape===[0,2,4,30][mode];}catch{return false;}};
        if(matching())return;
        request(mode);
        let retry=0;
        const timer=window.setInterval(()=>{if(++retry>=4)window.clearInterval(timer);request(mode);},1200);
        return ()=>window.clearInterval(timer);
    },[site,mode,response,data]);
    const comparison=useMemo(()=>{
        if(!data)return;
        if(!mode)return {study:data.study,note:"Recorded conversion surface.",mode:0};
        try{
            const [key,shape]=JSON.parse(response);
            if(key===site&&shape===[0,2,4,30][mode])return applyStudy(data.study,site,response);
        }catch{return;}
    },[data,site,response,mode]);
    const study=comparison?.study;
    const soil=Number(comparison&&"soil" in comparison?comparison.soil:0)||0;
    const ready=!!study && (!mode || (comparison?.mode===[0,2,4,30][mode] && study[3][0][7]!==undefined));
    const terrainFit=useMemo(()=>ready&&study?screenTerrain(study):undefined,[ready,study]);
    const area=data?Math.abs(data.ring.reduce((sum,[x,y],i,r)=>{const b=r[(i+1)%r.length];return sum+x*b[1]-y*b[0];},0))/2:0;
    const blocked=(i:number)=>requirement(i,terrainFit,area);
    const payload=useMemo(()=>selected&&data&&mainMode===0&&selected.draft.mode===0?
        link(site,data.ring,selected.study,selected.draft,selected.plan):undefined,[selected,data,mainMode,site]);
    const buildable=!sending&&gradeProposal===undefined&&!open&&!!payload?.ready&&!!selected&&!!data&&mainMode===0&&selected.draft.mode===0&&[1,2].includes(selected.draft.count)&&!selected.draft.wide&&selected.plan.entrances.length===selected.draft.count&&(editing||status==="Ready "+site)&&!locked;
    const busy=skipReview&&open;
    const candidate=!!selected&&!busy&&!open&&!locked&&gradeProposal===undefined&&selected.draft.mode===mainMode&&!blocked(kind);
    const confirmed=candidate&&chosen===selected;
    function submit(){
        if(!confirmed||!buildable||!payload?.ready||editing&&kind!==state?.kind)return;
        explain("");setAbort(false);send(true);notifyBuild("Checking the plan and pausing the city…");
        trigger("landfillLifecycle","buildSavedPark",JSON.stringify({...payload,replace:editing}));
    }
    // On redesign, try the original survey first. A quick pass cannot stand in
    // for a missing entrance or a player-requested detailed survey.
    const reuseBuilt=editing&&!mode&&!detailed&&!skipReview;
    const coversDraft=(sites:GateSite[])=>d.gates.every(id=>sites.some(g=>g.id===id));
    const activeScan=scan?.study===study && scan?.wide===d.wide&&(!scan.coarse||skipReview&&!detailed||reuseBuilt&&coversDraft(scan.sites))?scan:undefined;
    useEffect(()=>{
        if(backoff||!open||!data||!study||!ready||activeScan)return;
        fail("");report("0%");
        const check:GateCheck={local:0,samples:0,reached:0};
        const fast=skipReview&&quick&&!detailed||reuseBuilt;
        if(!mode){
            const hit=recentRoutes.find(e=>e.site===site&&e.source===raw&&e.result.wide===d.wide&&(!e.result.coarse||fast&&(!reuseBuilt||coversDraft(e.result.sites))));
            if(hit){seconds(0);report("Reused matching survey");setScan({...hit.result,study});return;}
        }
        let coarse=fast;
        let work=scanPark(data.ring,study,d.wide,check,coarse);
        const began=Date.now();
        let previous=-1;
        seconds(0);
        let timer:number;
        function advance(){
            try {
                const start=Date.now();
                const time=Math.floor((start-began)/1000);
                if(time!==previous){seconds(time);previous=time;}
                if(time>=300){fail("Survey stopped after 5 minutes. Cancel and try another layout or width.");return;}
                do {
                    const r=work.next();
                    if(r.done){
                        if(coarse&&(!r.value.length||reuseBuilt&&!coversDraft(r.value))){
                            coarse=false;
                            Object.assign(check,{visited:0,local:0,samples:0,reached:0});
                            work=scanPark(data!.ring,study!,d.wide,check);
                            continue;
                        }
                        const result={check,study:study!,wide:d.wide,sites:r.value,coarse};
                        if(!mode){
                            recentRoutes.unshift({site,source:raw,result});
                            if(recentRoutes.length>2)recentRoutes.pop();
                        }
                        setScan(result);report("100%");return;
                    }
                    report((coarse?"Quick":"Detailed")+" / "+(r.value===58&&check.visited ? (Math.floor(check.visited/4000)*4000)+" route steps checked" : r.value+"%"));
                }while(Date.now()-start<5);
                timer=window.setTimeout(advance,16);
            }catch{fail("Could not read the site's fence or height samples.");}
        }
        timer=window.setTimeout(advance,30);
        return ()=>window.clearTimeout(timer);
    },[open,data,study,ready,d.wide,activeScan,skipReview,mode,site,raw,detailed,round,backoff,reuseBuilt]);
    useEffect(()=>{
        if(backoff||!open||!data||!study||!ready||!activeScan)return;
        const timer=window.setTimeout(()=>{
            try {
                const p=build(data.ring,study,d,activeScan.sites);
                if(!p){if(quick&&skipReview)nextDefault("The trail does not fit this boundary.");else fail("The current outline cannot be planned.");return;}
                const fit=placement.get(p);
                if(d.kind===1&&d.gates.length){
                    const candidate=d.features===0?p:step===5?build(data.ring,study,{...d,features:0},activeScan.sites):undefined;
                    const ok=!!candidate&&!!placement.get(candidate)?.lookout;
                    allowLookout(ok);
                    if((quick||step===5)&&d.features===0&&!ok){
                    explain("No flat lookout site. Using a Reserve without the optional lookout.");
                    setDraft({...d,features:2});return;}
                }
                if(skipFit&&!quick&&!d.mode&&!d.wide&&d.count===1&&d.gates.length===1&&!fit?.ready){
                    // Advance once per timer so Cancel remains available. Skip keeps the chosen entrance.
                    const options=alternatives({...d,gates:quick?[recommendFirst(activeScan.sites)?.id??d.gates[0]]:d.gates,layout:0},activeScan.sites);
                    let i=retry;
                    while(i<options.length&&(skipFit&&options[i].gates[0]!==d.gates[0]||
                        options[i].layout===d.layout&&options[i].gates[0]===d.gates[0]))i++;
                    if(i<options.length){
                        attempt(i+1);explain("Checking "+(i+1)+" of "+options.length+" / "+pathStyles[options[i].layout]+" for a connected trail and a flat park service area.");
                        setDraft(options[i]);return;
                    }
                }
                if(retry&&!quick)explain(fit?.ready?"Found a fit using "+pathStyles[d.layout]+". Review the entrance before building.":"No safe fit in the layouts checked. Try another entrance or a flatter site.");
                fitSkip(false);
                draw({draft:d,study,plan:p});fail("");
            }catch{fail("The recorded diagram is incomplete.");}
        },85);
        return ()=>window.clearTimeout(timer);
    },[open,data,study,ready,d,activeScan,quick,skipFit,retry,step,backoff]);
    useEffect(()=>{
        if(!playing||!open||tick>=finishTick)return;
        const t=window.setTimeout(()=>seek(tick+2),280);
        return ()=>window.clearTimeout(t);
    },[playing,open,tick]);
    useEffect(()=>{zoom(-1);},[raw]);
    const plan=shown&&shown.draft===d&&shown.study===study&&ready?shown.plan:undefined;
    const sites=activeScan?.sites??[];
    const faces=useMemo(()=>plan&&data&&step===3?sideGroups(data.ring,plan):[],[plan,step,data]);
    const indices=useMemo(()=>new Map(sites.map(g=>[g.id,sideIndex(faces,g)])),[faces,sites]);
    const side=(g:GateSite)=>indices.get(g.id)??-1;
    const edges=Array.from(new Set(sites.map(g=>g.edge)));
    const visible=edge<0?sites:sites.filter(g=>side(g)===edge);
    const allEdges=faces.length;
    const check=activeScan?.check.byEdge?.[faces[edge]?.parent];
    const steps=["Topography",d.kind?"Habitat":"Meadow style","Access","Entrance sites","Trails",...(d.kind?["Lookout"]:[]),"Lighting","Additional features","Review"];
    const last=steps.length-1;
    const enough=!!plan&&plan.gaps.length===d.count&&plan.openings.length>0&&plan.entrances.length===d.count&&d.gates.every(id=>purpose(d,id)!==0);
    const missingLookout=d.kind===1&&d.features===0&&(!plan||!placement.get(plan)?.lookout);
    const noPad=!!plan&&!d.mode&&!d.wide&&placement.get(plan)?.hasPad===false;
    const padHelp="No room for the park service beside this trail. It needs a 10 m wide spot with a slope of 5% or less. Try another trail layout or entrance.";
    const fitProblem=noPad&&enough&&!d.wide&&!d.mode&&!quick&&!warning;
    const [repairing,repair]=useState<Draft>();
    useEffect(()=>{
        if(!repairing)return;
        if(!open||!activeScan||!data||!study||d!==repairing||!fitProblem){repair(undefined);return;}
        const options=[0,1,2].filter(layout=>layout!==d.layout);
        let timer:number;
        function tryNext(){
            const layout=options.shift();
            if(layout===undefined){repair(undefined);explain("No other trail fits these entrances. Try Find a buildable plan to change entrances.");return;}
            try{
                const next={...d,layout};
                const candidate=build(data!.ring,study!,next,activeScan!.sites);
                if(candidate&&placement.get(candidate)?.ready&&candidate.entrances.length===d.count&&!candidate.conflicts.length){
                    repair(undefined);setDraft(next);attempt(0);fitSkip(false);play(false);seek(finishTick);
                    explain("Changed the trail to "+pathStyles[layout]+". Entrances kept. Review before saving.");return;
                }
                timer=window.setTimeout(tryNext,60);
            }catch{repair(undefined);explain("Could not check the other trails. Your draft is unchanged.");}
        }
        timer=window.setTimeout(tryNext,60);
        return ()=>window.clearTimeout(timer);
    },[repairing,open,activeScan,data,study,d,fitProblem]);
    const valid=!!plan&&!blocked(d.kind)&&enough&&plan.paths.length>0&&!plan.conflicts.length&&(!d.kind||plan.area>=2000);
    const reason=error||(!data?"A completed cap survey is required.":!ready?comparison?.note||"Waiting for terrain study...":
        !plan?activeScan?"Drawing the selected layout...":"Scanning slopes and fences  "+elapsed+" s of 300 s / "+progress:
        d.kind&&plan.area<2000?"Nature Reserve needs at least 2,000 m2.":blocked(d.kind)?blocked(d.kind):!plan.paths.length?"No connected trail fits. Try standard width or Fill Low.":
        !sites.length?"No clear fence openings. Inspect the edge survey.":
        !enough&&d.gates.some(id=>purpose(d,id)===0||!sites.find(g=>g.id===id)?.route.length)?"Gap only cannot connect a walk. Choose a green side, a point with a grade, then Trail opening.":!enough?"Choose "+d.count+" connected opening"+(d.count===2?"s":"")+". Choose a point and its format.":
        plan.entrances.length<d.gates.filter(id=>purpose(d,id)!==0).length?"Fence gaps planned. Trail connection unresolved. Preview only.":plan.conflicts.length?"Choose a gentler route. Standard trails allow 15% grade and wide paths 5%.":missingLookout&&steps[step]==="Lookout"?"Select a suitable site or skip the lookout.":noPad?(quick?"Checking space beside the trail…":padHelp):!d.mode&&!d.wide&&!placement.get(plan)?.ready?"This layout cannot be built. Use Find a buildable plan to try other entrances.":"After construction, connect each opening to a public path or sidewalk.");
    function apply(v:ReturnType<typeof revision>){
        setDraft(v.next);unlock(v.lock);warn(undefined);play(false);seek(finishTick);
        if(!v.next.mode&&layer>=7)shade(0);
    }
    function change(p:Partial<Draft>){
        if(p.features===undefined){fitSkip(false);attempt(0);explain("");}
        const v=revision(d,p,step,through);
        if(!v.changed||warning)return;
        if(step===3){
            const removed=d.gates.filter(id=>!v.next.gates.includes(id)).length;
            review((removed?"Removed "+removed+" previous opening"+(removed===1?"":"s")+". ":"")+(through>v.lock?"Review "+steps.slice(v.lock+1,through+1).join(", ")+" again. ":"")+"Your saved plan has not changed.");
            apply(v);return;
        }
        if(v.warn)warn(v);else apply(v);
    }
    function stepTo(i:number){
        if(warning)return;
        unlock(old=>Math.max(old,i));go(i);zoom(-1);play(false);seek(finishTick);
    }
    function edit(k:number,reset=false,defaults=false){
        setReviewAll(defaults);startSite(site);setRound(0);setBackoff(0);
        const remembered=gapDrafts.get(site+"#"+k);
        const next=editing&&!reset&&memory?memory:(!reset && !defaults && ((remembered&&remembered.revision===data?.study[0]&&remembered.draft)||
            (saved[k]?.source===raw && saved[k]?.draft)))||fresh(k);
        attempt(0);fitSkip(false);explain("");markGaps("");
        setChecking(undefined);setDetailed(false);draw(undefined);
        const targetMode=defaults||reset?0:mainMode;
        setDraft(next.mode===targetMode?{...next,surface:2,style:0}:{...next,surface:2,style:0,mode:targetMode,gates:[],uses:{},targets:{}});auto(defaults);warn(undefined);unlock(0);go(0);zoom(-1);play(false);seek(finishTick);shade(0);fail("");show(true);
    }
    function close(save:boolean,select=false){ setDetail(false);setChecking(undefined);
        if(save&&valid&&plan&&study){
            gapDrafts.delete(site+"#"+d.kind);
            const accepted={soil,plan,draft:d,study,source:raw};
            store(prev=>{const next=prev.slice();next[d.kind]=accepted;return next;});
            if(select)selectPlan(accepted);
            grade(d.kind,d.mode);choose(d.kind);
        }
        confirmAction(null);play(false);show(false);
    }
    const first=sites.find(h=>h.id===d.gates[0]);
    const recommended=!d.gates.length?recommendFirst(sites):d.count===2&&first&&d.gates.length===1?recommendSecond(first,sites):undefined;
    function stopDefault(message:string){
        setChecking(undefined);auto(false);direct(false);explain(message);
        if(skipReview){show(false);setDetail(false);}
        else stepTo(3);
    }
    function waitForSite(note:string){
        if(!skipReview){stopDefault(note);return;}
        setChecking(undefined);
        const seconds=Math.min(60,5*Math.pow(2,Math.min(round,4)));
        setBackoff(seconds);explain(note+" Checking again in "+seconds+" s. Cancel to stop.");
    }
    useEffect(()=>{
        if(!open||!quick||!skipReview||!backoff)return;
        const timer=window.setTimeout(()=>{
            trigger("landfillLifecycle","readMeadowPreview",site);
            setRound(r=>r+1);setBackoff(0);setScan(undefined);setChecking(undefined);fail("");attempt(0);
            setDetailed(true);draw(undefined);setDraft({...fresh(kind),lighting:0,features:kind?2:fresh(kind).features});
            explain("Rechecking the full survey without optional features.");
        },backoff*1000);
        return ()=>window.clearTimeout(timer);
    },[open,site,quick,skipReview,backoff]);
    function nextDefault(note:string){
        if(!activeScan)return;
        const options=alternatives({...d,gates:[recommendFirst(activeScan.sites)?.id??d.gates[0]],layout:0},activeScan.sites);
        let i=retry;
        while(i<options.length&&options[i].layout===d.layout&&options[i].gates[0]===d.gates[0])i++;
        setChecking(undefined);
        if(i<options.length&&options[i].gates[0]){
            attempt(i+1);explain("Checking option "+(i+1)+" of "+options.length+". "+note);
            setDraft(options[i]);return;
        }
        if(activeScan.coarse){
            setDetailed(true);attempt(0);setScan(undefined);draw(undefined);setDraft(fresh(d.kind));
            explain("Trying the full terrain survey. "+note);return;
        }
        waitForSite("No safe layout yet. "+note);
    }
    useEffect(()=>{
        if(backoff||!quick||!open)return;
        if(error){waitForSite(error);return;}
        if(!data){waitForSite("Waiting for the site survey.");return;}
        if(!activeScan||!plan||!study)return;
        if(!d.gates.length){
            if(recommended){setDraft({...d,gates:[recommended.id]});return;}
            nextDefault("No trail connects to the perimeter.");return;
        }
        if(!valid||missingLookout||noPad||!placement.get(plan)?.ready||plan.entrances.length!==d.count){
            nextDefault(noPad?"Looking for a flatter spot beside a trail. No action needed.":reason);return;
        }
        if(!skipReview){auto(false);stepTo(last);return;}
        if(!checking||checking.draft!==d||checking.source!==raw){
            const token=site+"-"+Date.now()+"-"+(++serial);
            setChecking({token,draft:d,source:raw});
            explain("Checking trail slopes, openings and available park assets with the game.");
            trigger("landfillLifecycle","inspectSavedPark",JSON.stringify({...link(site,data.ring,study,d,plan),request:token,replace:editing}));
            return;
        }
        const reply=readInspection(inspection,checking.token);
        if(!reply)return;
        const [,result,message]=reply;
        if(result==="ok"){
            setChecking(undefined);auto(false);close(true,true);direct(false);
            explain("Plan selected. Build or Rebuild will pause the city and verify placement.");return;
        }
        if(result==="stop"){
            if(!/invalid plan|invalid park|unsupported|unrecognized/i.test(message))waitForSite(message);
            else stopDefault("No changes made. "+message);
            return;
        }
        if(message.includes("lamp unavailable")&&d.lighting){setChecking(undefined);setDraft({...d,lighting:0});explain("Trying the layout without optional lamps.");return;}
        if(d.kind===1&&d.features===0){setChecking(undefined);setDraft({...d,features:2});explain("Checking without the optional lookout.");return;}
        nextDefault(message);
    },[quick,open,activeScan,plan,data,study,d,error,checking,inspection,raw,backoff]);
    useEffect(()=>{
        if(!checking||!open||!quick)return;
        const timer=window.setTimeout(()=>waitForSite("Waiting for a reply from the game."),20000);
        return ()=>window.clearTimeout(timer);
    },[checking,open,quick]);
    useEffect(()=>{
        if(!open||!quick||!skipReview||backoff)return;
        const timer=window.setTimeout(()=>waitForSite("Survey time limit reached."),300000);
        return ()=>window.clearTimeout(timer);
    },[open,quick,skipReview,backoff,round]);
    const unavailable=(g:GateSite)=>d.count===2&&!d.gates.includes(g.id)&&
        (d.gates.length===2||!!first&&!pairAllowed(first,g,!!d.customPair));
    const [notice,tell]=useState("");
    const [point,inspect]=useState("");
    
    useEffect(()=>{tell("");inspect("");},[step,site,open,d.wide,d.count]);
    const quality=(i:number)=>sites.some(g=>side(g)===i&&g.route.length)?2:sites.some(g=>side(g)===i)?1:0;
    const meaning=["Brown - No usable opening","Orange - Fence gaps only, no trail","Green - Trail route available. Park fit checked separately"];
    const [reviewNote,review]=useState("");
    useEffect(()=>review(""),[open,site]);
    const sideCounts=(i:number)=>{const group=sites.filter(g=>side(g)===i);const trails=group.filter(g=>g.route.length).length;
       return "Side "+(i+1)+" · "+meaning[quality(i)]+" · "+trails+" with a trail, "+(group.length-trails)+" gaps only";};
    const changedEntrance=reviewNote&&<div className={s.notice} role="status">{reviewNote}</div>;
    function visit(i:number){
        zoom(i);inspect("");tell(i<0?"Showing all sides. Choose a numbered side to inspect its openings.":"Side "+(i+1)+" · "+meaning[quality(i)]);
    }
    function suggest(g:GateSite){
        const i=side(g);zoom(i);inspect(g.id);
        tell("Showing side "+(i+1)+", point "+(sites.filter(h=>side(h)===i).indexOf(g)+1)+". Select an opening format below to use it.");
    }
    function pick(g:GateSite){
        if(edge<0)zoom(side(g));
        if(unavailable(g)){tell("Remove an opening or choose a point that meets the spacing rule.");return;}
        inspect(g.id);tell("Side "+(side(g)+1)+" · "+meaning[quality(side(g))]+". Choose an opening format.");
    }
    function assign(g:GateSite,n:number){
        if(unavailable(g)||(!g.route.length&&n!==0))return;
        const gates=d.gates.includes(g.id)?d.gates:d.count===1?[g.id]:[...d.gates,g.id];
        change({gates,uses:{...d.uses,[g.id]:n}});
        tell(n===0?"Fence gap only is a preview. Choose a point with a trail to continue.":"Opening selected. Connect the outside path yourself after construction.");
    }
    const chosenPoint=visible.find(g=>g.id===point);
    const formats=chosenPoint&&<div className={s.bubble}>
        {!d.gates.includes(point)&&d.count===1&&d.gates.length>0&&<p className={s.notice}>Choosing a format here replaces the previous opening. You will need to review the trail and later steps again.</p>}
        <Choices title={"Point "+(visible.indexOf(chosenPoint)+1)+" · Opening format"} items={[
        ["Fence gap only","Preview a break in the fence without an internal trail. Cannot be built alone."],
        ["Trail opening","Connect the internal walk to the fence opening."],
        ["Marked entrance and trail","Connect the same walk and mark the entrance in blue on the plan."]]}
        value={d.gates.includes(point)?purpose(d,point):-1}
        disabled={[false,!chosenPoint.route.length,!chosenPoint.route.length]} choose={n=>assign(chosenPoint,n)}/>
        {changedEntrance}
        {d.gates.includes(point)&&<>
        <Choices title="Your outside connection" items={[["Road sidewalk","You extend a sidewalk to this opening after construction."],["External path","You connect a public path to this opening after construction."]]}
            value={target(d,point)} choose={n=>change({targets:{...d.targets,[point]:n}})}/>
        <p>This is a reminder only. The park ends at the fence.</p>
        <button className={s.cancel} onClick={()=>{change({gates:d.gates.filter(x=>x!==point)});inspect("");tell("Opening removed from this draft. Any remembered copy is unchanged.");}}>Remove opening</button></>}
        <button data-tip="Close these options without changing your choices." onClick={()=>inspect("")}>Done</button>
    </div>;
    const edgeControls=step===3&&data&&<>
        <div className={s.key}>{meaning.map((m,i)=><div key={m}><span style={{backgroundColor:["#664941","#ab6717","#287b58"][i]}}/>{m}</div>)}</div>
        <div className={s.row}><button onClick={()=>visit(-1)}>Overview</button>
        <button onClick={()=>stepTo(2)}>Change access options</button></div>
        <div className={s.list}>
            <button disabled={edge<=0} onClick={()=>visit(edge-1)}>Previous side</button>
            {Array.from({length:allEdges},(_,i)=>
                <button key={i} className={[s.normal,s.gapOnly,s.routed][quality(i)]}
                 style={{border:i===edge?"2px solid #ffc443":"2px solid transparent",width:"49px"}}
                 data-tip={"Side "+(i+1)+" · "+meaning[quality(i)]+" · "+sites.filter(g=>side(g)===i&&g.route.length).length+" trail routes / "+sites.filter(g=>side(g)===i).length+" openings"} onClick={()=>visit(i)}>{i+1}</button>)}
            <button disabled={edge>=allEdges-1} onClick={()=>visit(edge+1)}>Next side</button>
        </div>
        {!chosenPoint&&changedEntrance}
        {notice&&<p role="status" className={s.notice}>{notice}</p>}
        {edge>=0&&edge<allEdges&&<>
            <p>{sideCounts(edge)+" · "+Math.round(faces[edge]?.length??0)+" m exposed"}</p>
            {!visible.length&&<p className={s.notice}>{!check?"Waiting for survey":!check.total?"No exterior fence opening on this edge.":!check.clear?"Opening width blocked or missing terrain samples.":"No spaced opening fits."}</p>}
            {!!visible.length&&<p>Grade is the steepest slope on the surveyed approach. Distance is the trail length. A star marks the suggested point.</p>}
            {visible.map((g,i)=><React.Fragment key={g.id}><button className={point===g.id||d.gates.includes(g.id)?s.chosen:s.normal}
                data-tip={unavailable(g)?"Spacing or opening count prevents this choice.":g.route.length?"Inspect the available entrance formats for this route.":"Inspect a fence opening without a trail. Preview only."}
                disabled={unavailable(g)} onClick={()=>pick(g)}>{(recommended===g?"★ ":"")+"Point "+(i+1)+(d.gates.includes(g.id)?" · Selected":"")+" · "+(g.route.length?g.grade.toFixed(1)+"% grade / "+Math.round(g.distance)+" m":g.detour?"Detour too long · Gap only":"Gap only")}</button>
                {point===g.id&&formats}</React.Fragment>)}
        </>}
    </>;
    const checkSave=valid&&!missingLookout&&!noPad&&!!plan&&(!!d.mode||d.wide||!!placement.get(plan)?.ready);
    const canNext=!blocked(d.kind)&&!(steps[step]==="Lookout"&&missingLookout)&&!!plan && ready && !error && (step!==3 || enough) && (step!==4 || valid);
    return <>
        <div className={s.shelf}>
            <div className={s.title}>{post?"Post-conversion / "+names[kind]:"Conversion plans"}</div>
            {state?.rebuilding&&!post&&<div className={s.note}>Rebuild in progress. See Post-conversion for the timer.</div>}
            {state&&!state.readOnly&&!finished&&(!state.rebuilding||post)&&<div key={"timer-"+state.kind} className={s.clock} data-park-progress="true" role="status">
                <strong>{names[state.kind]+" / "+(status.startsWith("Stopped")||status.startsWith("Incomplete")?"Stopped":state.phase)}</strong>
                {!(status.startsWith("Stopped")||status.startsWith("Incomplete"))&&<>
                <div>{state.elapsed+"s elapsed / "+(state.left<0?"Estimating time left":"about "+state.left+"s left")}</div>
                <div className={s.meter}><div style={{width:100*state.elapsed/Math.max(1,state.elapsed+Math.max(1,state.left))+"%"}}/></div>
                <div>{control==="clockPaused"?"City paused. Press Play to continue.":control==="clock"?"Following the city clock.":"Play follows the city clock. Paths briefly pause the city."}</div></>}
                {control==="holding"&&<div>Finishing this placement before pausing.</div>}
                {control==="held"&&<div>Construction paused. Continue resumes work with the city paused.</div>}
                {control==="working"&&<ActionButton tooltip="Stop at a safe point when the city is paused. Press Play to resume automatically." onClick={()=>action("sync")}>Follow city clock</ActionButton>}
                {control==="aborting"&&<div>Finishing the current placement before undoing it. Do not save.</div>}
                {["working","held","holding","clockPaused","clock"].includes(control)&&<>
                    <ActionButton onClick={()=>action(control==="held"||control==="holding"||control==="clockPaused"?"continue":"hold")}>{control==="held"||control==="holding"||control==="clockPaused"?"Continue construction":"Pause construction"}</ActionButton>
                    {confirmAbort?<><p>Remove this attempt and restore the fence? Native costs may remain.</p>
                    <ActionButton onClick={()=>{setAbort(false);action("abort");}}>Confirm abort</ActionButton>
                    <ActionButton onClick={()=>setAbort(false)}>Keep building</ActionButton></>:<ActionButton onClick={()=>setAbort(true)}>Abort construction</ActionButton>}
                </>}
            </div>}
            {!state&&!hasBuildStatus&&<div className={s.notice}>Before building, keep a separate save. Wait for verification before saving. Up to two parks of each type per city. Disconnect external paths and clear visitors before changing an existing park. Saved customizations are temporary until built.</div>}
            {controlError&&<div className={s.notice}>{controlError}</div>}
            {state?.error&&<div className={s.notice}>{state.error}</div>}
            {hasBuildStatus&&status!==state?.error&&<div className={s.notice}>{status}</div>}
            {(!state||finished||state.readOnly)&&<>
            {!post&&<div style={{opacity:finished ? .6 : 1}}>
            <Dropdown key={locked?"locked":"choice"} label="Conversion templates" defaultOpen={!locked}>
                <div className={gallery.gallery} aria-label="Conversion template previews">
                  {[0,4,8,12].map(start=><div className={gallery.galleryRow} key={start}>
                    {catalog.slice(start,start+4).map((name,j)=>{
                        const i=start+j, later=i>=names.length;
                        const design=saved[i]?.source===raw?saved[i]:undefined;
                        const reason=blocked(i);
                        const status=later?"For a later version":design?"Customized":reason||"Available";
                        if(!name)return <div key={i} className={gallery.gallerySlot}><ActionButton className={gallery.templateCard+" "+s.tile} current={false} label={"Reserved slot "+(i-12)} disabled={true} tooltip="For a later version" onClick={()=>{}}><span className={s.mini}/><span className={s.caption}/><span className={s.status}/></ActionButton></div>;
                        return <div key={name} className={gallery.gallerySlot}>
                            <ActionButton className={gallery.templateCard+" "+s.tile} current={kind===i} label={name}
                                disabled={later} tooltip={[name,status,reason].filter(Boolean).join(" / ")}
                                onClick={()=>{if(!later){confirmAction(null);choose(i);}}}>
                                {design&&data?<span className={s.mini}><MapView tiny ring={data.ring} study={design.study} d={design.draft} plan={design.plan} layer={0} edge={-1} sites={[]}/></span>:<img src={art[i]} alt=""/>}
                                <span className={s.caption}>{name}</span>
                                <span className={s.status}>{status}</span>
                            </ActionButton>
                        </div>;
                    })}
                  </div>)}
                </div>
                        </Dropdown></div>}
            <GradingOptions key={"grading-"+kind+!!state} mode={mainMode} disabled={!data||!!state||busy} select={m=>{selectPlan(undefined);if(m!==mainMode&&(selected||memory))propose(m);else {propose(undefined);grade(kind,m);}}}
                details={data&&!open&&<>
                    <div className={s.note}>{comparison?.note||"Checking the recorded terrain..."}</div>
                    <Dropdown label="Grading details">
                        <div className={s.note}>{names[kind]+" · "+data.study[3].length+" surveyed heights"}</div>
                        <div className={s.note}>{redistribution(data.study,data.ring.length)}</div>
                        <div className={s.note}>Preview only. The existing cap and waste stay in place.</div>
                    </Dropdown>
                </>}/>
            {!state&&gradeProposal!==undefined&&<div className={gallery.confirmation}>Changing grading requires a new entrance and trail check. Your saved plan stays available. Switch back to its grading to use it again.
                <button onClick={()=>propose(undefined)}>Keep grading</button>
                <button onClick={()=>{grade(kind,gradeProposal);propose(undefined);}}>Change grading</button>
            </div>}
            {selected&&mainMode!==selected.draft.mode&&<div className={s.notice}>Grading changed. Open Customize template to review and save the new surface. The saved plan below is unchanged.</div>}
            {!post&&terrainFit&&<div className={s.note}>{["Terrain check for later templates","Scenic Hill Park - "+(blocked(5)||"Hill detected"),"Plaza - "+(blocked(6)||"Flat ground detected")].map(line=><div key={line}>{line}</div>)}</div>}
            {terrainFit&&blocked(kind)&&<div className={s.notice}>{blocked(kind)}</div>}
            <strong className={s.planTitle}>{(locked?"Browsing / ":"")+names[kind]}</strong>
            {post&&finished&&state?.draft&&<Dropdown label="Built layout" defaultOpen>
                <dl className={s.planDetails}>{optionValues(state.draft).map((v,i)=><div key={i}><dt>{optionLabels[i]}</dt><dd>{v}</dd></div>)}</dl>
                <p>{state.readOnly?"Restored from this city. Layout and removal are locked.":"Pause and inspect the existing layout before confirming any changes."}</p>
            </Dropdown>}
            <div className={s.note}>{kind?"Woodland, habitat clearings and narrow trails.":"An open rural meadow with a managed walk and light planting."}</div>
            {memory&&memory.gates.length>0&&<div className={s.note}>{(editing&&!selected?"Built layout":selected?"Saved plan":"Session draft")+" / Fence openings on original sides "+memory.gates.map(id=>Number(id.split("/")[0])+1).join(", ")}</div>}
            {!data&&<div className={s.notice}>Park construction needs a matching terrain survey and a finished cap. If this persists after closure, the saved grade may lack park data. Keep your pre-grading save.</div>}
            {selected&&data&&<Dropdown key={"saved-"+kind} label={chosen===selected?"Selected plan":"Saved customization"} defaultOpen>
                <MapView ring={data.ring} study={selected.study} d={selected.draft} plan={selected.plan} layer={0} edge={-1} sites={[]} small/>
                <dl className={s.planDetails}>
                    {optionValues(selected.draft).map((value,i)=><div key={i}><dt>{optionLabels[i]}</dt><dd>{value}</dd></div>)}
                </dl>
                <div className={s.note}>{selected.plan.gaps.length+" openings / "+selected.plan.entrances.length+" linked to trails"}</div>{selected.draft.gates.map(id=><div className={s.notice} key={id}>{description(selected.draft,id)+" / "+accessWarning(selected.draft,selected.plan,id)}</div>)}<Dropdown label="Estimated resources"><Ledger plan={selected.plan} d={selected.draft} tick={finishTick} soil={selected.soil}/></Dropdown>
            </Dropdown>}
            {!locked&&<div className={gallery.options}>
                <ActionButton disabled={busy||!data||!ready||!!blocked(kind)} onClick={()=>{direct(false);edit(kind,true,true);}}>Review default template (optional)</ActionButton>
                <ActionButton disabled={busy||!data||!ready||!!blocked(kind)} onClick={()=>{direct(true);edit(kind,true,true);}}>Select default template</ActionButton>
                <ActionButton disabled={busy||!data||!!blocked(kind)} onClick={()=>{direct(false);edit(kind);}}>Customize template</ActionButton>
                <div className={candidate?s.lit:s.arrow} aria-hidden="true">↓</div>
                {adjustment&&<div className={s.note}>{adjustment}</div>}
                {confirmed?<div role="status" style={{color:"#ade5b3"}}>{names[kind]+" already selected. Use "+(editing?"Rebuild":"Build")+" below."}</div>:<ActionButton disabled={!candidate} onClick={()=>confirmAction("select")}>{"Select saved "+names[kind]+" plan"}</ActionButton>}
                {pending&&pending!=="defaults"&&<div className={gallery.confirmation}>
                    <p>{pending==="reset"?editing?"Discard this draft and return to the built layout?":"Clear the saved customization and remembered entrances for "+names[kind]+" only?":"Select this "+names[kind]+" design for this survey?"}</p>
                    <button className={s.cancel} onClick={()=>confirmAction(null)}>Cancel</button>
                    <button className={s.primary} onClick={approve}>{pending==="reset"?"Reset customization":"Confirm selection"}</button>
                </div>}
                <div className={confirmed?s.lit:s.arrow} aria-hidden="true">↓</div>
                {confirmed&&<div className={s.note}>{"Selected plan - "+names[kind]+" / "+selected?.draft.count+" opening"+(selected?.draft.count===1?"":"s")+" / "+(payload?.lights.length??0)+" lamp"+(payload?.lights.length===1?"":"s")}</div>}
                {selected&&(!hasBuildStatus||editing)&&!buildable&&<div className={s.note}>{mainMode||selected.draft.mode?"Grading studies are preview only. Use Recorded to build.":selected.draft.wide?"Use a 2 m walk to build.":selected.plan.entrances.length!==selected.draft.count?"Connect a trail to each gate.":payload?.pads.length===0?padHelp:!payload?.ready?"Review the route, pad and lookout.":"Waiting for the matching site."}</div>}
                <div className={s.note}>Build pauses for setup and path placement. A running city resumes automatically. If you start paused, press Play to follow city time or let construction finish while paused. Use a disposable city only. Native costs apply. Construction uses paved paths and cuts openings in the existing fence. Connect public paths separately. Save only after verification finishes. Keep your pre-build save.</div>
                {editing&&<div className={s.notice}>Keep a separate save. Rebuilding clears the old layout first. Recovery can fail and native costs can apply again. Wait for verification before saving.</div>}
                <div role="status" className={s.notice} data-park-build-status="">
                    {noticeBuild||state?.error||feedback||(hasBuildStatus?status:confirmed?"Ready to build. Build briefly pauses the city for setup.":"")}
                </div>
                <div className={s.buildRow}>
                    <button className={s.abort} style={{backgroundColor:confirmed?"#963831":"#303030",color:confirmed?"white":"#bdbdbd"}} disabled={!confirmed} onClick={()=>{selectPlan(undefined);confirmAction(null);}}>Cancel build</button>
                    <button className={s.construct} style={{backgroundColor:confirmed&&buildable?"#286c43":"#303030",color:confirmed&&buildable?"white":"#bdbdbd"}} disabled={!confirmed||!buildable} onClick={submit}>{sending?"Checking plan…":(editing?"Rebuild ":"Build ")+names[kind]}</button>
                </div>
                <ActionButton disabled={busy||(editing?!selected:!selected&&!memory&&!mainMode)} onClick={()=>confirmAction("reset")}>Reset customization</ActionButton>
            </div>}
            {finished&&!editing&&<div className={s.note}>{state?.readOnly?"Saved park. Changes and removal are locked after reload.":"Browse only. Redesign in Post-conversion or confirm demolition here while paused."}</div>}
            {finished&&!post&&!state?.readOnly&&<Dropdown label="Commence conversion demolition">
              {demolish?<div className={gallery.confirmation}>{"Remove "+names[state!.kind]+" and restore"} the original fence? This clears the layout. Remain paused. No refund.
                <button onClick={()=>askRemove(false)}>Keep park</button>
                <button className={s.abort} onClick={()=>{askRemove(false);selectPlan(undefined);trigger("landfillLifecycle","removeSavedPark",site);}}>Confirm demolition</button>
              </div>:<ActionButton onClick={()=>askRemove(true)}>Remove {names[state!.kind]}</ActionButton>}
            </Dropdown>}
            </>}
        </div>
        {busy&&open&&createPortal(<div style={{position:"fixed",right:"20px",top:"75px",width:"355px",zIndex:9999,pointerEvents:"auto"}}><div className={s.clock} role="status">
            {adjustment&&<div>{adjustment}</div>}<strong>{"Checking "+names[kind]+" defaults"}</strong><div>{backoff?"Waiting for a fresh check":activeScan?"Survey complete. Testing layouts.":"Survey "+(round+1)+" / "+elapsed+" s / "+progress}</div><div>Keep this site selected. Cancel stops all retries.</div>
            <button onClick={()=>{explain("Default search canceled. Your saved plan is unchanged.");close(false);}}>Cancel scan</button>
        </div></div>,document.querySelector("[data-landfill-overlay]")??document.body)}
        {open&&!skipReview&&createPortal(<div className={s.overlay} onMouseDown={e=>e.stopPropagation()}>
            <section role="dialog" aria-label="Park configuration" className={s.dialog} style={detail?{width:"100vw",maxWidth:"100vw",height:"100vh",padding:5}:undefined}><HelpBubble/>
                <div className={s.top}><div><div className={s.title}>{names[d.kind]+" / "+(detail?"Detailed conversion map":"Conversion designer")+""}</div>
                    <div className={s.sub}>{"Step "+(step+1)+" of "+steps.length+"   /   "+steps[step]+"   /   Preview only"}</div></div>
{reuseBuilt&&activeScan?.coarse&&!detail&&!quick&&!warning&&<button disabled={!!repairing} data-tip="Look for more entrances and turns. This can take several minutes. Your built park stays in place." onClick={()=>{setDetailed(true);setScan(undefined);draw(undefined);}}>Search more routes</button>}<button className={s.primary} onClick={()=>setDetail(v=>!v)}>{detail?"Back to designer":"Detailed map"}</button>{!detail&&<button disabled={quick||!!warning} onClick={()=>confirmAction("defaults")}>Reset template</button>}</div>
                {reviewNote&&!detail&&<div className={gallery.confirmation} role="status">{reviewNote}
                    <button onClick={()=>review("")}>Dismiss</button>
                </div>}
                {pending==="defaults"&&<div className={gallery.confirmation}>Reset this working draft? Your saved plan will stay available.
                    <button onClick={()=>confirmAction(null)}>Keep editing</button><button className={s.cancel} onClick={approve}>Reset draft</button></div>}
{!detail&&                <div className={s.nav}>{steps.map((title,i)=><button key={title} disabled={!reviewAll&&i>through||!!warning||quick&&!reviewAll} style={!reviewAll&&i>through||!!warning||quick&&!reviewAll?{backgroundColor:"#303030",color:"#aaa"}:undefined} className={i===step?s.chosen:s.normal}
                    onClick={()=>{if(reviewAll)auto(false);stepTo(i);}}>{i+1}. {title}</button>)}</div>}
                {quick&&<div className={s.note}>Checking the default route against the selected terrain… <button onClick={()=>auto(false)}>Customize instead</button></div>}
                <div className={s.body} style={quick?{pointerEvents:"none",opacity:.6}:undefined}>
{!detail&&                    <div className={s.panel} data-landfill-scroll="">
                        <div className={s.title}>{steps[step]}</div>
                        {step===0&&<>
                            <p>Compare the recorded surface with an add-only soil study. Existing waste and cap heights stay fixed.</p>
                            <GradingOptions disabled={editing} mode={d.mode} select={mode=>{
                                change({mode});shade(mode?4:0);}}/>
                            <p>{comparison?.note?.replace(/³/g,"3").replace(/[^\x20-\x7e]/g," ")}</p>
                            {study&&data&&<p>{"Survey "+study[0]+" / "+study[3].length+" samples  "+redistribution(study,data.ring.length)}</p>}
                            <p>Fill Low protects mound tops and fills depressions. Rolling hills adds relief where the ground permits.</p>
                        </>}
                        {step===1&&<>
                            <Buttons label={d.kind?"Habitat preset":"Ground cover"} items={d.kind?habitats:["Wildflowers","Mown meadow","Mixed grass"]} index={d.habitat}
                                select={habitat=>{const preset=reservePresets[habitats[habitat]];
                                    change(d.kind?{habitat,trees:preset.trees,shrubs:preset.bushes,clearings:preset.clearings,features:preset.lookout?0:2}:{habitat});}}/>
                            <Amount label="Trees per hectare" value={d.trees} step={d.kind?10:5} min={d.kind?20:0} max={d.kind?450:150} change={trees=>change({trees})}/>
                            {d.kind?<><Amount label="Shrubs per hectare" value={d.shrubs} step={10} min={0} max={400} change={shrubs=>change({shrubs})}/>
                                <Amount label="Clearings" value={d.clearings} step={1} min={0} max={8} change={clearings=>change({clearings})}/></>:
                                <Buttons label="Boundary planting" items={["Open","Hedge","Woodland"]} index={d.edgePlanting} select={edgePlanting=>change({edgePlanting})}/>}
                            <p>{d.kind?"Keep woodland around natural clearings. Tree symbols are capped at 900.":"Walks are planned first. Trees follow the route, leaving the centre open."}</p>
                        </>}
                        {step===2&&<>
                            <Buttons label="Trail and gate width" items={["2 m walk / 4 m gap","4 m walk / 6 m gap"]} index={Number(d.wide)}
                                select={i=>change({wide:!!i})}/>
                            <Buttons label="Fence location preference (study only)" items={routes} index={d.route} select={route=>change({route})}/>
                            <p>{["Keep the outer boundary.","Move eligible sections uphill. Leave the toe open there.","Keep the exterior and add protection at steep crests."][d.route]}</p><p>{"The map and builder keep the surveyed route. This preference is a planning note only. Protected panels "+(plan?.guards.length??0)}</p>
                            <p>{"Template fence · "+fenceFor(d.kind)+". The original stays if a compatible replacement is unavailable."}</p>
                            <Buttons label="Fence openings" items={["One","Two (manual)"]} index={d.count-1} select={i=>i+1!==d.count&&change({count:i+1,customPair:false,gates:d.gates.slice(0,1)})}/>
                            <p>{"Maximum grade "+(d.wide?5:15)+"%. Excludes protected ground, missing cells and safety panels."}</p>
                            <p>{edges.length+" edges with openings / "+sites.filter(g=>g.route.length).length+" routed points"}</p>
                            {activeScan&&<p>{activeScan.check.local+" of "+activeScan.check.samples+" rail samples have clear width. The trail reaches "+activeScan.check.reached+" terrain cells."}</p>}
                        </>}
                        {step===3&&data&&<>
                            <p>{d.gates.length+" of "+d.count+" openings. Choose a side, then a point and its format. Every opening needs an internal trail to build."}</p>
                            {d.count===2&&<Buttons label="Second opening" items={["Different sides","Custom spacing"]} index={d.customPair?1:0}
                                select={i=>!!d.customPair!==(i===1)&&change({customPair:i===1,gates:d.gates.slice(0,1)})}/>}

                            {recommended&&<button className={s.routed} data-tip="Focus the suggested point and show its options. This does not select it." onClick={()=>suggest(recommended)}>{"Show suggested side "+(side(recommended)+1)+" / point "+(sites.filter(h=>side(h)===side(recommended)).indexOf(recommended)+1)}</button>}
                            {d.gates.map((id,i)=><button key={id} data-tip="Inspect this opening, edit its format or remove it." onClick={()=>{const g=sites.find(x=>x.id===id);if(g)pick(g);}}>{"Opening "+(i+1)+" · Side "+((indices.get(id)??-1)+1)+" · "+uses[purpose(d,id)]}</button>)}
                            <p>Optional session memory keeps the full draft for Customize. It does not build or save to the city.</p>
                            <div className={s.row}>
                            <button disabled={!enough||!study} className={s.primary} onClick={()=>{
                                if(!enough||!study)return;
                                gapDrafts.set(site+"#"+d.kind,{revision:study[0],draft:d});markGaps(JSON.stringify(d));tell("Draft remembered for this template.");
                            }}>Remember draft</button>
                            {stored&&<button onClick={()=>{gapDrafts.delete(site+"#"+d.kind);markGaps("");tell("Forgot the copy. Your current draft is still open.");}}>Forget draft</button>}
                            </div>
                            {stored&&<p>{JSON.stringify(stored.draft)===JSON.stringify(d)?"This draft is remembered.":"The remembered copy still has your earlier choices."}</p>}
                            {edgeControls}
                        </>}

                        {step===4&&<>
                            <Buttons label="Trail layout" items={pathStyles} index={d.layout} select={layout=>change({layout})}/>
                            <p>Built paths use paving. Earth and gravel were preview colors only. The building symbol marks the existing landfill access area.</p>
                            {!d.kind&&<Buttons label="Furnishings" items={["Decks","Benches","None"]} index={d.features} select={features=>change({features})}/>}
                            <p>Entrances stay on your chosen points. Red markers show furnishings that fit the terrain.</p>
                        </>}
                        {steps[step]==="Lookout"&&<>
                            <Buttons label="Lookout" disabled={[!plan||!lookoutOK,false]} items={["Include","Skip"]} index={d.features===0?0:1} select={i=>{attempt(0);fitSkip(i===1);explain("");change({features:i?2:0});}}/>
                            <><Buttons label="Lookout search area" items={["Anywhere","West","East"]} index={d.side} select={side=>change({side})}/>
                                <p>{plan?.candidates.some(c=>c.id==="lookout")?"Pink marks the highest eligible spot beside a trail in this area.":"The search chooses the highest suitable ground beside a trail. If Include is unavailable, try another area or keep Skip."}</p></>
                        </>}
                        {steps[step]==="Lighting"&&<>
                            <Buttons label="Park lighting" items={["None","Entrances only","Spaced (32 m)","Frequent (16 m)"]} index={d.lighting??0} select={lighting=>change({lighting})}/>
                            <p>Yellow dots show lamps on suitable ground beside paths. Entrances take priority. The lighting phase starts after paths and planting.</p>
                            <p>{(plan?.lights?.length??0)+(plan?.lights?.length===1?" park lamp planned. ":" park lamps planned. ")+(d.lighting===2?"32 m minimum spacing.":d.lighting===3?"16 m minimum spacing.":"")}</p>
                            {!!d.lighting&&plan&&!plan.lights?.length&&<p>No suitable lamp sites. Choose another entrance or continue without lighting.</p>}
                        </>}
                        {steps[step]==="Additional features"&&<p>Reserved for a later version. Continue to review.</p>}
                        {step===last&&plan&&<>
                            <p>{(plan.lights?.length??0)+(plan.lights?.length===1?" park lamp":" park lamps")}</p>
                            <p>Construction uses paved paths and the surveyed boundary. The template fence depends on available game assets. Costs below are estimates.</p>
                            <p>{summary(d)}</p>{d.gates.map(id=><div key={id} className={s.notice}>{description(d,id)+" / "+accessWarning(d,plan,id)}</div>)}
                            <div className={s.row}>
                                <button className={s.primary} onClick={()=>{if(tick>=finishTick)seek(0);play(!playing||tick>=finishTick);}}>
                                    {tick>=finishTick?"Simulate construction phase":playing?"Pause":"Continue construction simulation"}</button>
                                <button disabled={tick>=finishTick} onClick={()=>{play(false);seek(finishTick);}}>Stop</button>
                            </div>
                            <Ledger d={d} plan={plan} tick={tick} soil={soil}/>
                        </>}
                        {warning&&<div className={gallery.confirmation} role="alert">
                            {warning.loss?"This will clear affected entrance selections. ":""}
                            {through>warning.lock?"Review "+steps.slice(warning.lock+1,through+1).join(", ")+" again. ":""}
                            Your saved plan stays unchanged.
                            <button onClick={()=>warn(undefined)}>Keep choices</button>
                            <button className={s.primary} onClick={()=>apply(warning)}>Apply change</button>
                        </div>}
                    </div>}
<div className={s.map} style={detail?{padding:4,overflow:"hidden",minHeight:0}:undefined}>
                        {detail&&<ItemLayers visible={items} set={setItems}/>}
                        <div data-landfill-scroll="" style={detail?{order:3}:undefined}>
                        <Buttons label="Lifecycle map / Topography layers" items={layers.slice(0,d.mode?9:7)} index={layer} select={shade}/>
                        <div className={s.note}>{["Layout without elevation colours.","Ground before grading.","Surface after grading.","Surface after capping.","Surface with the proposed changes.","Height added by capping, measured from the graded surface.","All fill above the capped surface.","Surface before this proposal.","Only the soil added by this proposal."][layer]}</div>
                        {!detail&&<ItemLayers visible={items} set={setItems}/>}
</div><div style={detail?{flex:1,minWidth:0,minHeight:0,display:"flex",flexDirection:"column"}:undefined}>                        {shown&&data&&<MapView large={detail} ring={data.ring} study={shown.study} plan={shown.plan} d={shown.draft}
                            edge={step===3&&!detail?edge:-1} sites={step===3&&!detail?visible:[]} layer={layer} visible={items} tick={tick} select={detail?undefined:pick} focus={step===3&&!detail?visit:undefined}/>}
                        <div className={s.note}>
                            {items.paths&&!!shown?.plan.access.length&&"Building symbol = existing landfill access area. "}
                            {!!plan?.gaps.length&&"Blue dot = marked entrance. A triangle means the outside connection is unverified. Connect the opening to a sidewalk or public path after building."}
                        </div>
                        {plan&&<div className={s.note}>{"Fence openings "+plan.gaps.length+" · Openings connected to a park trail "+plan.entrances.length+" · Open spaces without trees "+plan.clearings.length+" · Young trees "+plan.candidates.filter(c=>c.kind==="sapling").length+" · Planned structures and fixtures "+plan.candidates.filter(c=>c.kind==="fixture").length}</div>}</div>
                    </div>
                </div>
{!detail&&                <div className={s.footer}>
                    <div className={s.note}>{adjustment?adjustment+" ":""}{reason}</div>
                    {fitProblem&&<button disabled={!!repairing} data-tip="Try other trail layouts with these entrances. Your current park stays in place." onClick={()=>{explain("");repair(d);}}>{repairing?"Checking trails…":"Try other trails"}</button>}
                    {(fitProblem||step===last&&!checkSave)&&!quick&&!warning&&!repairing&&<button data-tip="Replace the draft with checked defaults, including new entrances. Your park stays in the city until you choose Rebuild." onClick={()=>{direct(true);edit(d.kind,true,true);}}>Find a buildable plan</button>}
                    <button className={s.cancel} onClick={()=>close(false)}>Cancel</button>
                    <button disabled={!step||!!warning} onClick={()=>stepTo(step-1)}>Back</button>
                    {step<last&&<button className={s.primary} data-tip={canNext?hints.Next:reason} disabled={quick||!canNext||!!warning} onClick={()=>stepTo(step+1)}>Next</button>}
                    <button className={s.primary} data-tip={step!==last?"Finish the review before saving.":!checkSave?reason:hints["Save plan"]} disabled={quick||!!warning||!checkSave||step!==last} style={{opacity:checkSave&&step===last?1:.38}} onClick={()=>{close(true,true);explain("Plan saved and selected for this session. Build to place it in the city.");}}>Save plan</button>
                </div>}
            </section>
        </div>,document.querySelector("[data-landfill-overlay]")??document.body)}
    </>;
}

function Ledger({plan,d,tick,soil}:{plan:Preview;d:Draft;tick:number;soil:number}){
    const bill=useMemo(()=>estimate(plan,d.kind,2,fenceFor(d.kind),soil),[plan,d,soil]);
    let total=0,used=0;
    const fmt=(n:number)=>Math.round(n).toLocaleString();
    return <div className={s.ledger}>
        {bill.rows.map((r,i)=>{
            const f=Math.min(1,Math.max(0,tick/phaseTicks-i));
            const n=Math.floor(f*r.units);
            total+=r.units*r.rate; used+=n*r.rate;
            return <div key={i} className={s.group}><b>{(i+1)+". "+phases[d.kind][i]+"   "+Math.floor(f*100)+"%"}</b>
                <div>{n+" / "+r.units+" "+r.unit+" "+(i===3?r.name:"")+" at "+r.rate+" each   ~"+fmt(n*r.rate)}</div></div>;
        })}
        <b>{"Estimated cost   "+fmt(used)+" / "+fmt(total)}</b>
        <p>{"Unpriced quantities   "+fmt(soil)+" m3 added soil, "+bill.aggregate+" m3 base, "+bill.shrubs+" shrubs."}</p>
        <p>Illustrative rates in city currency. No money or materials spent.</p>
    </div>;
}




