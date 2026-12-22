type Segment = {index:number; length:number; along:readonly number[]};
// Two survey intervals. Keep the source indices and real polygon for area, access and collision tests.
export function curveRuns(edges: readonly Segment[]) {
    const result = new Map<number, { first:number; last:number; length:number }>();
    const n = edges.length;
    if (n < 3) return result;
    const turns = edges.map((a,i) => {
        const b = edges[(i+1)%n];
        if (Math.max(a.length,b.length)>16 || (i+1<n && b.index!==a.index+1)) return 0;
        const [x,y]=a.along, [u,v]=b.along;
        const angle=Math.atan2(x*v-y*u,x*u+y*v)*180/Math.PI;
        return Math.abs(angle)<=40 ? Math.sign(angle) || 2 : 0;
    });
    let start=turns.findIndex(t=>!t);
    // A shallow S bend is still one continuous run, including across node zero.
    let run:Segment[]=[];
    for(let k=1;k<=n;k++){
        const i=(start+k)%n, t=turns[i];
        run.push(edges[i]);
        if(k<n && t) continue;
        if(run.length>1){
            const group={first:run[0].index,last:run[run.length-1].index,length:run.reduce((s,e)=>s+e.length,0)};
            for(const e of run) result.set(e.index,group);
        }
        run=[];
    }
    return result;
}
