import type { Edge, GradingProfiles, MapPoint } from "./landfill-grading-draft-model";
import { clearsWithGrading, clipAcross } from "./landfill-plat-survey";
import type { PlatFeature, SurveyBounds } from "./landfill-plat-survey";

// Screening only. Keep the full-edge proposal separate from the fixed-ratio construction record.
export function* adaptiveOutward(edge: Edge, profiles: GradingProfiles, features: readonly PlatFeature[], bounds: SurveyBounds) {
    const rows = profiles.filter(r => r[0] === edge.index).sort((a,b) => a[1]-b[1]);
    const reach = profiles.terrain?.[3]?.surveyRun;
    if (!rows.length || !reach || !(edge.length > 0)) return undefined;
    const n = Math.ceil(edge.length / 2), step = edge.length / n;
    const rise = (x: number) => {
        const j = rows.findIndex(r => r[1] >= x);
        const a = rows[j < 0 ? rows.length-1 : Math.max(0,j-1)], b = rows[j < 0 ? rows.length-1 : j];
        const t = (x-a[1]) / (b[1]-a[1] || 1);
        return Math.max(1,(a[2]-a[4])*(1-t)+(b[2]-b[4])*t);
    };
    const limits = Array(n).fill(reach) as number[], causes = Array(n).fill("Survey boundary") as string[];
    const restrict = (i: number, room: number, name: string) => {
        if (room < limits[i]) { limits[i] = Math.max(0,room); causes[i] = name; }
    };
    for (let i=0; i<n; i++) {
        for (const s of [i*step,(i+1)*step]) for (const axis of [0,1]) {
            const at = edge.start[axis]+s*edge.along[axis], d = -edge.inward[axis];
            const min = axis ? bounds.minZ : bounds.minX, max = axis ? bounds.maxZ : bounds.maxX;
            if (at<min || at>max) restrict(i,0,"Survey boundary");
            else if (d) restrict(i,((d>0 ? max : min)-at)/d,"Survey boundary");
        }
    }
    // Clip the actual obstacle polygon to each strip, including the fence and terrain buffer.
    for (let k=0; k<features.length; k++) {
        if (!(k%32)) yield;
        const f=features[k];
        if (clearsWithGrading(f)) continue;
        const pad=.5+Math.max(4,f.terrainBlendWidth || 0);
        const polygon=f.polygon?.length ? f.polygon : [[f.minX,f.minZ],[f.maxX,f.minZ],[f.maxX,f.maxZ],[f.minX,f.maxZ]];
        const points: MapPoint[]=polygon.map(([x,z])=>{
            x-=edge.start[0]; z-=edge.start[1];
            return [-x*edge.inward[0]-z*edge.inward[1],x*edge.along[0]+z*edge.along[1]];
        });
        const along=points.map(p=>p[1]);
        const last=Math.min(n-1,Math.floor((Math.max(...along)+pad)/step));
        for(let i=Math.max(0,Math.floor((Math.min(...along)-pad)/step));i<=last;i++){
            const strip=clipAcross(clipAcross(points,i*step-pad,1),(i+1)*step+pad,-1);
            if(strip.some(p=>p[0]>=-pad)) restrict(i,Math.min(...strip.map(p=>p[0]))-pad,f.name);
        }
    }
    const heights=Array.from({length:n+1},(_,i)=>rise(i*step));
    const caps=limits.map((run,i)=>Math.min(10,run/Math.max(heights[i],heights[i+1])));
    // Both ends obey the tighter adjacent clearance. Limit the ratio change in both directions.
    const knots=heights.map((_,i)=>Math.min(caps[i-1]??10,caps[i]??10));
    const change=step/8;
    for(let i=1;i<=n;i++) if(knots[i-1]>=2) knots[i]=Math.min(knots[i],knots[i-1]+change);
    for(let i=n-1;i>=0;i--) if(knots[i+1]>=2) knots[i]=Math.min(knots[i],knots[i+1]+change);
    const samples=Array.from({length:n*4+1},(_,k)=>{
        const i=Math.min(n-1,Math.floor(k/4)), t=k/4-i, u=t*t*(3-2*t);
        const ratio=knots[i]*(1-u)+knots[i+1]*u;
        return {station:k*step/4, ratio, run:ratio*(heights[i]*(1-t)+heights[i+1]*t)};
    });
    const blocked=caps.map((cap,i)=>({cap,at:i*step,end:(i+1)*step,name:causes[i]})).filter(b=>b.cap<2);
    return {samples,blocked,limits,step};
}

// Use the same screened choices as manual grading so confirmation and reload
// always reproduce the fitted span. Never reuse an obstructed whole edge.
export function adaptiveFit<T extends {ratio:number;candidate?:{section?:readonly number[]}}>(options:readonly T[], count:number) {
    let best:T|undefined, widest=0;
    for (const option of options) {
        if (!option.candidate || !Number.isFinite(option.ratio) || option.ratio<2 || option.ratio>10) continue;
        const [a,b]=option.candidate.section ?? [0,count];
        if (!(a>=0 && b<=count && b>a)) continue;
        if (b-a>widest || (b-a===widest && option.ratio>(best?.ratio??0))) {
            best=option; widest=b-a;
        }
    }
    return best;
}
