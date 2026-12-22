import React,{useEffect,useState} from "react";
import {createPortal} from "react-dom";
import {ActionButton} from "./landfill-ui-controls";
import {ConversionGallery,ConversionEditor,materialQuantities,useConversionTiming,type Workflow,type Plan,type MaterialAmounts} from "./landfill-conversion";
import {ConversionRedesign,ConversionDemolition} from "./landfill-conversion-changes";
import type {TemplateId,Choices} from "./landfill-conversion-diagram";
import styles from "./landfill-lifecycle.module.scss";

// No city entity, live workflow or command dispatch is accepted by this component.
const area=10000;
const defaults:Choices={ground:0,layout:0,features:0,access:0,perimeter:0};
const amounts=(p:Plan):MaterialAmounts=>{
    const m=materialQuantities(p.template,p.choices,area,100);
    return [m[0].quantity,m[1].quantity,m[2]?.quantity??0];
};
const scale=(a:MaterialAmounts,k:number)=>a.map(x=>Math.floor(x*k)) as MaterialAmounts;
const zero:MaterialAmounts=[0,0,0];
type Phase="idle"|"build"|"complete"|"redesign"|"remove";
export function ConversionPractice({completed,visible}:{completed:boolean;visible:boolean}){
    const [generation,reset]=useState(0);
    return <div style={{display:visible?"block":"none"}}>
        <Practice key={generation} completed={completed} visible={visible} reset={()=>reset(n=>n+1)}/>
    </div>;
}
function Practice({completed,visible,reset}:{completed:boolean;visible:boolean;reset:()=>void}){
    const [delivery,build,remove,rebuild,approval,demolition]=useConversionTiming();
    const [phase,setPhase]=useState<Phase>(completed?"complete":"idle");
    const [ticks,setTicks]=useState(0);
    const [paused,pause]=useState(false);
    const [plan,selectPlan]=useState<Plan|undefined>(completed?{template:"meadow",choices:defaults}:undefined);
    const [drafts,saveDrafts]=useState<Workflow["site"]["drafts"]>({});
    const [id,preview]=useState<TemplateId>("meadow");
    const [editor,edit]=useState<Workflow["editor"]>(null);
    const [draft,redesign]=useState<Choices>();
    const [replacement,replace]=useState<Plan>();
    const [enabled,enable]=useState(false);
    const [feedback,say]=useState("");
    const [soil,quote]=useState(0);
    const active=phase==="build"||phase==="redesign"||phase==="remove";
    const done=phase!=="idle"&&phase!=="build";
    const duration=phase==="remove"?approval+demolition:phase==="redesign"?remove+rebuild:delivery+build;
    function start(next:Phase){
        setTicks(0);pause(false);setPhase(next);say("");
    }
    useEffect(()=>{
        if(!visible||paused||!active||editor)return;
        if(ticks>=duration){
            if(phase==="remove"&&replacement){
                selectPlan(replacement);preview(replacement.template);replace(undefined);enable(false);redesign(undefined);
                start("build");return;
            }
            if(phase==="redesign"&&draft&&plan){selectPlan({...plan,choices:draft});redesign(undefined);}
            start("complete");say("Practice complete. Only the sample changed.");return;
        }
        const handle=window.setTimeout(()=>setTicks(t=>t+Math.max(1,Math.ceil(duration/100))),200);
        return ()=>window.clearTimeout(handle);
    },[active,visible,paused,ticks,duration,phase,editor]);
    const required=plan?amounts(plan):zero;
    const recovery=scale(required,.5),demolitionCost=scale(required,.1);
    const replacementCost=replacement?amounts(replacement):zero;
    const kind=phase==="remove"?2:phase==="redesign"?1:0;
    function open(template:TemplateId,initial:Choices,redesign=false){
        edit({site:"",siteId:0,revision:0,template,initial,area,redesign,practice:true});
    }
    const workflow:Workflow={
        siteKey:"",editor,feedback,redesignFeedback:feedback,previewId:id,preview,
        site:{area,ready:true,plan,drafts,
            stock:scale(required,done?1:Math.min(1,ticks/Math.max(1,delivery))),
            run:phase==="idle"?undefined:{step:done?4:ticks<delivery?2:3,paused,area,percent:done?100:100*ticks/Math.max(1,duration),
                deliveryLeft:Math.max(0,delivery-ticks),buildLeft:Math.max(0,build-Math.max(0,ticks-delivery)),abortLeft:Math.max(0,delivery+build-ticks),
                deliveryTotal:delivery,buildTotal:build,materialPercent:100,deliveryBlocked:false},
            change:done?{kind,enabled,draft,replacement,elapsed:ticks,demolitionCost,recovery,replacementCost,
                net:replacementCost.map((n,i)=>Math.max(0,n+demolitionCost[i]-recovery[i])) as MaterialAmounts,
                demolitionReceived:scale(demolitionCost,Math.min(1,ticks/Math.max(1,approval))),
                recovered:scale(recovery,Math.max(0,Math.min(1,(ticks-approval)/Math.max(1,demolition)))),early:zero,demolitionDeliveries:demolitionCost}:undefined},
        customize:t=>open(t,drafts[t]??defaults),
        customizeRedesign:()=>{if(plan&&!active)open(plan.template,draft??plan.choices,true);},
        save:c=>{if(!editor)return;
            if(editor.redesign)redesign(c);
            else {saveDrafts({...drafts,[editor.template]:c});if(plan?.template===editor.template)selectPlan({...plan,choices:c});}
            say("Saved in this practice tab only.");edit(null);},
        cancel:()=>edit(null),
        reset:t=>{const d={...drafts};delete d[t];saveDrafts(d);if(plan?.template===t)selectPlan({...plan,choices:defaults});},
        select:t=>{selectPlan({template:t,choices:drafts[t]??defaults});say("Sample selected.");},
        begin:()=>{if(plan&&!active)start("build");},pause:()=>pause(!paused),abort:()=>start("idle"),resetConversion:reset,
        soil:n=>{if(n){quote(n);say("Soil plan calculated. Sample only, "+[0,300,500,800][n]+" m3.");}
            else if(soil){say("Sample fill confirmed. No terrain changed.");quote(0);}},
        rebuild:()=>{if(draft&&!active){enable(false);replace(undefined);start("redesign");}},
        enableDemolition:on=>{enable(on);if(!on)replace(undefined);},
        selectReplacement:t=>replace({template:t,choices:drafts[t]??defaults}),
        demolish:()=>{if(enabled&&replacement&&!active)start("remove");},
        abortDemolition:()=>start("complete")
    };
    return <>
        <h3>{completed?"Post-conversion practice":"Post-capping practice"}</h3>
        <p className={styles.note}>Separate 1 ha example. Accelerated timers and sample costs only. No changes to your city. Leaving Development clears both examples.</p>
        <ActionButton onClick={reset}>Reset this example</ActionButton>
        <ConversionGallery workflow={workflow} ready={!editor} practice/>
        {done&&<><ConversionRedesign workflow={workflow}/><ConversionDemolition workflow={workflow} practice/></>}
        {visible&&editor&&createPortal(<div className={styles.confirmationOverlay} onMouseDown={e=>e.stopPropagation()}>
            <ConversionEditor session={editor} save={workflow.save} cancel={workflow.cancel}/>
        </div>,document.querySelector("[data-landfill-overlay]")??document.body)}
    </>;
}