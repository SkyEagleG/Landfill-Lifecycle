import React, { useLayoutEffect, useRef, useState } from "react";
import { createPortal } from "react-dom";
import { ActionButton, Dropdown } from "./landfill-ui-controls";
import styles from "./landfill-grading-draft.module.scss";

type Entries = [string,string][];
const destinations: Entries = [
    ["Automatic","Finds room for equal mounds. Other slopes and existing destinations can change their positions. Try this first when room is tight."],
    ["Central mound","One rounded summit. Choose the 12 m pad version for a level top with 1:4 sides."],
    ["Clustered","Keeps the group close together without overlapping. Separate pockets of space may only fit a spread-out group."],
    ["Compare relocation options","Choose which edge to keep, then preview a different layout. This edge is the one you are editing. Close returns to your draft without applying the example."],
    ["Multiple mounds","Choose spacing first, then a count from two to five. Changing another slope can change the available counts."],
    ["Oblong flat pad","One elongated level top with rounded ends. The calculator checks four directions and tries smaller tops if needed. The diagram shows an example."],
    ["Shared waste placement","Under Waste relocation, choose Combine waste to refit the listed edges into one rounded mound, one flat pad or 2–5 equal mounds. Choose spacing under Multiple mounds. Confirm to replace those destinations. Choose a separate layout to split an edge off. Larger mounds and pads can limit conversion."],
    ["Spread out","Leaves extra room between mounds. If space is limited, try Automatic or fewer mounds."],
    ["Wide flat pad","One broad circular top. Both adjustable pads favor low profiles with 1:6 sides. Width and height depend on waste volume and the ground beneath. A flat top alone does not guarantee a future use."]
];
const terms: Record<string, Entries> = {
    "Landfill operations": [
        ["Capacity","The amount of waste the building and its storage area can hold."],
        ["Operating","The facility can handle waste. Check its own info panel for activity and service problems."],
        ["Pre-grade mode","An experimental hold that fills the selected site and pauses processing and transfers for grading."],
        ["Storage area","The editable landfill boundary. Adding an exterior slope does not move this boundary."]
    ],
    "Grading and closure": [
        ["Capping","The sequence of protective layers from dirt through grass."],
        ["Closed","The cap is complete. Check Post-closure to review possible uses."],
        ["Grading","Reshaping the site before the protective layers go on."],
        ["Plat survey","A snapshot of the site outline, ground and nearby constraints."],
        ["Pre-capping","Preparation, clearing, fencing and grading before the cover layers are installed."]
    ],
    "Waste destinations": destinations,
    "Materials and reuse": [
        ["Application","Installation of a layer. It can start once the minimum delivery arrives."],
        ["Conversion","A later use for a closed site. The preview does not build a park."],
        ["Imported soil","Extra fill required by the grade. It is separate from the waste already at the site."],
        ["Recorded grade","The shape saved by the project for later checks. Flattening visible terrain does not rewrite it."]
    ]
};
const gradingTerms: Record<string, Entries> = {
    "Edges and slopes": [
        ["Adaptive","Compares surveyed slopes to find a usable stretch. Check the chosen ratio and length before saving."],
        ["Crest","The top of the bank where the plateau starts to fall away. It can be inside the boundary."],
        ["Hybrid","Splits the horizontal run around the crest. It can require both waste relocation and imported fill."],
        ["Inward","Cuts into the landfill and may need a place to put displaced waste."],
        ["Outward","Adds a soil shoulder from the crest toward the surrounding ground."],
        ["Slope ratio","A 1 in 3 slope drops one metre over three horizontal metres. A 1 in 10 slope is gentler and needs more room."],
        ["Toe","The bottom of the slope where it meets nearby ground."]
    ],
    "Fit and obstacles": [
        ["Corner","Transition between adjacent slopes. A blocked outside corner can shrink or stay as it is."],
        ["Curved edge","A run of short sides can appear as Edges X–Y. Review the run together before choosing a slope."],
        ["Edge subsection","A continuous part of an edge that can fit the selected work."],
        ["Fence return","The part of the fence that connects a new outside perimeter to the original boundary."],
        ["Isolated end","Where a slope meets an unchanged side, the end blends toward nearby ground. The straight portion keeps its selected ratio. Protected access can limit the cut."],
        ["Landfill area node","A point where two edges meet."],
        ["Obstacle map","Shows surveyed features. Hiding a map layer does not remove the obstacle."]
    ],
    "Waste destinations": destinations,
    "Waste and reuse": [
        ["Cut","Volume removed from the old profile."],
        ["Fill","Volume needed to build the new profile. Review the soil estimate after all corners are fitted."],
        ["Mound","A receiving area for displaced waste. Its slopes must fit alongside other work."],
        ["Waste relocation","Where the remaining cut goes after usable fill has been accounted for."]
    ]
};
const questions: Entries = [
    ["Why does the landfill need to be full?","The plan uses the filled waste profile. Check eligibility before choosing a grade."],
    ["What does Skip grading keep?","It keeps the existing slopes. Steep areas can restrict later uses."],
    ["What does the recommended plan choose?","It checks outward, hybrid and inward options before leaving an edge unchanged. Review the map for the actual fit."],
    ["Why is the longest slope unavailable?","A gentle slope needs a longer run. Check the obstacle map and the space needed by the fence."],
    ["Why did a corner get smaller?","The join may have reached water or a protected object. The adjacent edges can still fit."],
    ["Where does the displaced waste go?","Open the edge in the editor and review Waste relocation if a surplus remains."],
    ["What gets cleared?","Begin Pre-capping lists the landscaping count and affected surfaces together. Cancel to keep them. Protected conflicts require a new plan or survey."],
    ["Why do material timers overlap?","The layer can start at the minimum delivery while the remainder is still arriving."],
    ["Can I undo clearing?","Abort cannot restore bulldozed landscaping. Keep a separate city save before you begin."],
    ["Where can I check the finished ground?","In Development, open the completed heightmap. Green marks higher ground. Closely spaced contour lines indicate a steeper slope."],
    ["Does a flat area guarantee a park?","No. The recorded grade, access and usable space matter. Review the conversion preview."]
];
const actions: Entries = [
    ["The panel shows no landfill","Select the main landfill building, then open Management. Check the site name above the tabs."],
    ["Pre-grade mode is unavailable","Enable it in Pre-capping when full. Maintenance > Utilities can fill and hold a site manually."],
    ["Conduct plat survey stopped","Keep the same facility selected. Read the site message and retry once the city finishes loading."],
    ["The recommended plan is still searching","Watch the count of ruled-out options. Leave the site selected and check notifications for the result."],
    ["Review or customize is gray","Uncheck Grading plan selected before work starts. Wait for any active search to finish."],
    ["I cannot open the map","Unlock the plan, open Review or customize, then select Open obstacle map under Nearby constraints."],
    ["My mound choice disappeared","Recheck Waste relocation after changing slopes. Try Automatic, shorten a subsection or change a competing edge. The comparison window previews alternatives without changing the plan."],
    ["A pad will not save","A footprint can fit on the map but fail on uneven ground. Check the measured waste and try a rounded mound or a different edge length."],
    ["I already graded before Abort","If the completed grade remains, use Continue to Capping. Regrading is a separate reset and needs its own approval."],
    ["Save grading plan is unavailable","Check each edited edge for a blocked slope, missing destination or incomplete subsection."],
    ["Begin pre-capping is gray","Check eligibility, save a plan and tick Select grading plan. Check whether another project is active."],
    ["A timer is not moving","Resume the simulation and check for a pending decision, delivery minimum or engineering issue."],
    ["My changes disappeared after loading","Save the grading plan first, then save the city. Check the city name and date when loading."]
];

function Guide({ grading }: { grading: boolean }) {
    const labels = grading ? [
        ["Choose an edge","Pick a numbered side on the surveyed outline."],
        ["Slope","Choose a type, then a ratio that fits."],
        ["Obstacle map","See the features that limit the work."],
        ["Save grading plan","Return to Pre-capping to confirm your draft."]
    ] : [
        ["Landfills","Select a site and check its status."],
        ["Management","Follow the selected site through closure."],
        ["Review or customize","Open the editor to inspect each slope."],
        ["Begin pre-capping","Check the plan first, then review clearing."]
    ];
    const dots = grading ? [[89,80],[104,186],[392,256],[507,323]] : [[170,69],[285,69],[285,216],[223,321]];
    return <>
        <h3>{grading ? "Inside the grading editor" : "From site selection to Pre-capping"}</h3>
        <p>{grading ? "Example with one outward shoulder. Numbers identify the controls used to check and save the slope." :
            "Example with a full landfill selected. The controls change as work progresses."}</p>
        <div style={{display:"flex",alignItems:"center",marginTop:"18px"}}>
            <div style={{width:"58%",position:"relative",marginRight:"30px"}}>
                <svg role="img" aria-label={grading ? "Grading editor with numbered callouts" : "Management window with numbered callouts"} viewBox="0 0 580 360" style={{width:"100%",height:"auto",display:"block"}}>
                    <rect width="580" height="360" rx="9" fill="#181617" stroke="#ba8b71"/>
                    <rect width="580" height="44" rx="6" fill="#875039"/>
                    <rect x="20" y="17" width="142" height="9" rx="4" fill="#f3d6bf"/>
                    {[495,523,551].map(x=><circle key={x} cx={x} cy="22" r="8" fill="#eed6bd"/>)}
                    {grading ? <>
                        <rect x="12" y="56" width="178" height="286" fill="#332823"/>
                        {[25,64,103,142].map(x=><rect key={x} x={x} y="66" width="35" height="28" rx="4" fill={x===64?"#b67243":"#68483c"}/>)}
                        {[111,151,191,231,271].map(y=><rect key={y} x="24" y={y} width="154" height="29" rx="4" fill={y===191?"#a36a3c":"#583d30"}/>)}
                        {[207,391].map(x=><g key={x} transform={"translate("+x+" 56)"}>
                            <rect width="170" height="151" fill="#22342f"/>
                            {x===391 && <path d="M24 86L105 34L155 65L151 95L75 137Z" fill="#b98f56"/>}
                            <path d="M24 86L105 34L132 61L57 110Z" fill="#4d937a" stroke="#ace5bb" strokeWidth="2"/>
                        </g>)}
                        <rect x="207" y="228" width="354" height="42" rx="5" fill="#734e40"/>
                        <rect x="436" y="305" width="125" height="38" rx="5" fill="#975c3d"/>
                    </> : <>
                        {[14,124,234,344,454].map(x=><rect key={x} x={x} y="55" width="105" height="31" rx="4" fill={x===234?"#ad6a44":"#694834"}/>)}
                        <rect x="15" y="100" width="545" height="22" fill="#8cbd93"/>
                        {[138,173,208,243].map(y=><rect key={y} x="15" y={y} width="545" height="28" rx="4" fill={y===243?"#415466":"#66453b"}/>)}
                        <rect x="16" y="280" width="16" height="16" stroke="#a3d785" fill="#334832"/>
                        <rect x="15" y="307" width="400" height="37" rx="5" fill="#17654f"/>
                        <rect x="426" y="307" width="135" height="37" rx="5" fill="#66453b"/>
                    </>}
                    {dots.map(([x,y],i)=><g key={i}><path d={`M${x} ${y} l37 -14`} stroke="#ffde80" strokeWidth="3"/><circle cx={x} cy={y} r="5" fill="#ffde80"/></g>)}
                </svg>
                {dots.map(([x,y],i)=><span key={i} style={{position:"absolute",left:(x+35)/5.8+"%",top:(y-26)/3.6+"%",borderRadius:"50%",width:"26px",height:"26px",display:"flex",justifyContent:"center",alignItems:"center",textAlign:"center",color:"#211910",backgroundColor:"#ffde80",fontWeight:"bold"}}>{i+1}</span>)}
            </div>
            <div style={{flex:1}}>{labels.map(([name,line],i)=><div key={name} style={{marginBottom:"20px"}}>
                <strong style={{color:"#ffde80"}}>{(i+1)+". "+name}</strong><p style={{marginTop:"4px"}}>{line}</p>
            </div>)}</div>
        </div>
    </>;
}

export function LandfillHelp({ grading=false, disabled=false }: { grading?:boolean; disabled?:boolean }) {
    const [open,setOpen]=useState(false);
    const [tab,setTab]=useState(0);
    const [sub,setSub]=useState(0);
    const box=useRef<HTMLElement>(null);
    useLayoutEffect(()=>{
        if(!open) return;
        const back=document.activeElement as HTMLElement|null;
        box.current?.focus();
        return ()=>back?.focus();
    },[open]);
    const tabs=grading ? ["Concepts and features","UI / Buttons"] :
        ["Concepts and terms","What if I’m having trouble with…","UI / Buttons","Other"];
    const groups=grading?gradingTerms:terms;
    const trouble=!grading && tab===1;
    const subs=tab===0?Object.keys(groups):trouble?["Understanding a concept or feature","A button that isn’t working properly"]:[];
    const nav=(items:string[],active:number,choose:(n:number)=>void)=><div className={styles.footerActions} style={{padding:"10px 16px",backgroundColor:"#312722",flexWrap:"wrap"}}>
        {items.map((label,i)=><ActionButton key={label} toggle={active===i} appearance={active===i?{backgroundColor:"#975c3d",borderColor:"#efbc92",color:"white"}:undefined} onClick={()=>choose(i)}>{label}</ActionButton>)}
    </div>;
    const faq: Entries=trouble?(sub===0?questions:actions):[
        ["Reporting an issue","Note the selected landfill, the stage, your last action and the exact message. A screenshot of the panel can help."],
        ["Testing safely","Keep a separate city save before experimenting with Development controls."],
        ["More guides","Reserved for future conversion and park guides."]
    ];
    return <>
        <ActionButton label="Help / Troubleshooting" tooltip="Help / Troubleshooting" disabled={disabled}
            appearance={{backgroundColor:"#eeeae6",borderRadius:"50%",width:"34px",height:"34px",minWidth:"34px",minHeight:"34px",padding:0,color:"#38251f",fontSize:"22px",fontWeight:"bold",alignSelf:"center"}}
            onMouseDown={e=>e.stopPropagation()} onClick={()=>{setTab(0);setSub(0);setOpen(true);}}>?</ActionButton>
        {open && createPortal(<div className={styles.overlay} style={{zIndex:10000}}
            onMouseDown={e=>e.stopPropagation()} onClick={e=>e.stopPropagation()} onDoubleClick={e=>e.stopPropagation()}>
            <section className={styles.dialog} style={{width:"1140px",height:"78vh"}} ref={box} tabIndex={-1} role="dialog" aria-modal="true" aria-label="Help / Troubleshooting"
                onKeyDown={e=>{
                    e.stopPropagation();
                    if(e.key==="Escape"){e.preventDefault();setOpen(false);}
                    if(e.key==="Tab"){
                        const buttons=box.current?.querySelectorAll<HTMLButtonElement>("button:not([disabled])");
                        if(!buttons?.length) return;
                        const first=buttons[0],last=buttons[buttons.length-1];
                        if(e.shiftKey && (document.activeElement===first || document.activeElement===box.current)){e.preventDefault();last.focus();}
                        else if(!e.shiftKey && document.activeElement===last){e.preventDefault();first.focus();}
                    }
                }}>
                <header className={styles.header}><div><h2>{grading?"Grading plan help":"Help / Troubleshooting"}</h2>
                    <p>{grading?"Explore slope choices, site constraints and waste routes.":"Landfill Lifecycle - V0.6 Beta Early Access"}</p></div>
                    <ActionButton onClick={()=>setOpen(false)}>{grading?"Back to grading plan":"Close help"}</ActionButton></header>
                {nav(tabs,tab,i=>{setTab(i);setSub(0);})}
                {!!subs.length && nav(subs,sub,setSub)}
                <div key={tab+"-"+sub} className={styles.body} data-landfill-scroll="" style={{flex:"1 1 auto",fontSize:"16px",padding:"20px 28px"}}>
                    {tab===0 ? <><h3>{subs[sub]}</h3>{groups[subs[sub]].map(([name,definition])=>
                        <div key={name} style={{display:"flex",padding:"13px 0",borderBottom:"1px solid #493832"}}>
                            <span style={{width:"10px",height:"10px",borderRadius:"50%",margin:"6px 14px 0 0",backgroundColor:"#dfa875"}}/>
                            <strong style={{width:"24%",color:"#ffd1a0"}}>{name}</strong><span style={{flex:1}}>{definition}</span></div>)}</> :
                        tab===(grading?1:2)?<Guide grading={grading}/> :
                        <>{faq.map(([q,a])=><Dropdown key={q} label={q}><p style={{padding:"8px 14px"}}>{a}</p></Dropdown>)}</>}
                </div>
            </section>
        </div>,document.querySelector("[data-landfill-overlay]")??document.body)}
    </>;
}
