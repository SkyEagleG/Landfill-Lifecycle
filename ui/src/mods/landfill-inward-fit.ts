import { sectionCount, getZones, slopeOutsideSurvey } from "./landfill-grading-draft-model";
import type { Edge, EdgeChoice, EdgeSection, MapPoint, GradingProfiles, SurveyPoint } from "./landfill-grading-draft-model";
import { platBlockers, platClearSections } from "./landfill-plat-survey";
import type { PlatFeature } from "./landfill-plat-survey";

// Preserve the original edge and its node numbers. Only the zone being cut
// changes. Rejecting the full width does not reject every shorter station run.
export function* inwardRanges(edge: Edge, choice: EdgeChoice, outline: MapPoint[], cells: readonly SurveyPoint[],
    features: readonly PlatFeature[], profiles?: GradingProfiles): Generator<void,EdgeSection[]> {
    const n=sectionCount(edge), step=edge.length/n;
    if(n<2 || n>=512 || !choice.ratio || choice.treatment!=="inward") return [];
    const whole={...choice,section:undefined};
    const blocked=platBlockers(edge,whole,cells,features,profiles);
    const spans:EdgeSection[]=blocked.length ? platClearSections(edge,whole,cells,blocked,features,undefined,profiles,7) : [[0,n]];
    const result:EdgeSection[]=[];
    for(const [a,b] of spans){
        let first=-1;
        for(let i=a;i<=b;i++){
            yield;
            const sub:EdgeChoice={...choice,section:[i,i+1]};
            const zone=i<b ? getZones([edge],{[edge.index]:sub},cells,profiles) : [];
            const valid=i<b && i*step>=7 && (n-i-1)*step>=7 && zone.length>0 &&
                !slopeOutsideSurvey(outline,zone,profiles?.terrain?.[3]?.surveyRun);
            if(valid){if(first<0)first=i;continue;}
            if(first>=0 && (i-first)*step>=16)result.push([first,i]);
            first=-1;
        }
    }
    return result.sort(([a,b],[c,d])=>(d-c)-(b-a)||a-c);
}
