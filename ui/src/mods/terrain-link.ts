import {faceOf,readStudy, type Point, type Preview, type Study} from "./meadow-preview-plan";
export function liveSurface(study:Study,live:number[]):Study{
 if(!live||live.length!==study[3].length)throw Error("Missing live terrain");
 return [study[0],study[1],study[2],study[3].map((row,i)=>{
  const c=row.slice(),h=live[i];
  if(!Number.isInteger(h)||Math.abs(h-(c[7]??c[2]))>2||h<c[6]-2)c[3]|=1024;
  return c;
 }),study[4]];
}
export function link(site:string,ring:Point[],study:Study,d:{lighting?:number;kind:number;mode:number;features:number;count:number;gates:string[]},p:Preview){
 const x=Math.min(...ring.map(a=>a[0])),z=Math.min(...ring.map(a=>a[1]));
 const s=readStudy(study,x,z),[,sy,,,,oy]=study[1];
 const world=(a:Point)=>[a[0]+x,s.elevation(a)/sy-oy,a[1]+z];
 const seats:Point[]=[],pads:Point[]=[];
 const distance=(a:Point,b:Point)=>Math.hypot(a[0]-b[0],a[1]-b[1]);
 const possible:Point[]=[];
 const keepFixture=(c:Preview["candidates"][number])=>c.kind==="fixture"&&(d.kind?c.id==="lookout":d.features===0);
 const fixed=p.candidates.filter(keepFixture);
 const clear=(a:Point,r:number)=>p.paths.every(line=>line.every((v,i)=>{
   if(!i)return true;
   const u=line[i-1],dx=v[0]-u[0],dz=v[1]-u[1];
   const t=Math.max(0,Math.min(1,((a[0]-u[0])*dx+(a[1]-u[1])*dz)/(dx*dx+dz*dz||1)));
   return distance(a,[u[0]+dx*t,u[1]+dz*t])>=r+p.pathWidth/2;
 }));
 for(const line of p.paths)for(let i=1;i<line.length;i++){
   const a=line[i-1],b=line[i],len=distance(a,b);if(len<7)continue;
   const dx=(b[0]-a[0])/len,dz=(b[1]-a[1])/len;
   for(let t=3;t<len-3;t+=4)for(const side of [-1,1]){
    const offset=(v:number):Point=>[a[0]+dx*t-dz*v*side,a[1]+dz*t+dx*v*side];
    const seat=offset(p.pathWidth/2+1.7),pad=offset(p.pathWidth/2+6);
    if(!pads.length&&s.pad(pad,5,5)&&clear(pad,5)&&fixed.every(c=>distance(c.point,pad)>10))pads.push(pad);
    if((d.kind||d.features===1)&&fixed.every(c=>distance(c.point,seat)>6)&&s.pad(seat,1.4,5)&&clear(seat,1.4)&&pads.every(q=>distance(q,seat)>6.5)&&
      seats.every(q=>distance(q,seat)>9)&&p.gaps.every(g=>distance(g.at,seat)>6))possible.push(seat);
   }
 }
 // Keep existing designs unchanged. Only fill sampling gaps when the
 // original four-metre pass found no usable footprint.
 if(!pads.length){
   seek: for(const line of p.paths)for(let i=1;i<line.length;i++){
     const a=line[i-1],b=line[i],len=distance(a,b);
     if(len<7)continue;
     const dx=(b[0]-a[0])/len,dz=(b[1]-a[1])/len;
     for(let t=4;t<len-3;t++)for(const side of [-1,1]){
       if((t-3)%4===0)continue;
       const off=(p.pathWidth/2+6)*side;
       const pad:Point=[a[0]+dx*t-dz*off,a[1]+dz*t+dx*off];
       if(s.pad(pad,5,5)&&clear(pad,5)&&fixed.every(c=>distance(c.point,pad)>10)){
         pads.push(pad);break seek;
       }
     }
   }
 }
 // Try short trail segments and nearby offsets only after both legacy passes fail.
 if(!pads.length){
   // The game's provider must bind to a long enough lane. The final native
   // curve and its height are rechecked by the construction system.
   const laneCenters:Point[]=[];
   for(const line of p.paths)for(let i=1;i<line.length;i++){
     const a=line[i-1],b=line[i];
     if(distance(a,b)>=12)laneCenters.push([(a[0]+b[0])/2,(a[1]+b[1])/2]);
   }
   search: for(const extra of [0,1,2,3,4])for(const line of p.paths)for(let i=1;i<line.length;i++){
     const a=line[i-1],b=line[i],len=distance(a,b);
     if(len<.5)continue;
     const dx=(b[0]-a[0])/len,dz=(b[1]-a[1])/len;
     const count=Math.ceil(len);
     for(let k=0;k<count;k++)for(const side of [-1,1]){
       const t=len*(k+.5)/count,off=(p.pathWidth/2+6+extra)*side;
       const pad:Point=[a[0]+dx*t-dz*off,a[1]+dz*t+dx*off];
       if(s.pad(pad,5,5)&&clear(pad,5)&&fixed.every(c=>distance(c.point,pad)>10)&&p.gaps.every(g=>distance(g.at,pad)>6)&&laneCenters.some(mid=>distance(mid,pad)<=39)){
         pads.push(pad);break search;
       }
     }
   }
 }
 // Farthest-first sampling distributes seats along the walks rather than at the first segment.
 while(seats.length<6){
   let best:Point|undefined,score=9;
   for(const a of possible){
    const free=Math.min(...pads.map(q=>distance(a,q)),...seats.map(q=>distance(a,q)),...p.gaps.map(g=>distance(g.at,a)));
    if(free>score){score=free;best=a;}
   }
   if(!best)break;
   seats.push(best);
 }
 const occupied=[...pads.map(at=>({at,r:6.5})),...seats.map(at=>({at,r:3}))];
 // Choose lamp locations after the pad and benches. Favor both gates before filling walks.
 const lights:Point[]=[];
 const level=d.lighting??0;
 const spacing=level===3?16:level===2?32:12;
 const offer=(a:Point,b:Point,t:number)=>{
   const len=distance(a,b);if(len<.01)return false;
   const dx=(b[0]-a[0])/len,dz=(b[1]-a[1])/len;
   for(const side of [1,-1]){
    const r=(p.pathWidth/2+1.65)*side;
    const q:Point=[a[0]+dx*t-dz*r,a[1]+dz*t+dx*r];
    if(!s.pad(q,.5,25)||!clear(q,1.1)||occupied.some(o=>distance(q,o.at)<o.r+1)||
       p.gaps.some(g=>distance(q,g.at)<4)||fixed.some(c=>distance(q,c.point)<6)||
       lights.some(l=>distance(l,q)<spacing)||p.oldRails.concat(p.guards).some(line=>line.some((v,i)=>{
           if(!i)return false;
           const u=line[i-1],x=v[0]-u[0],y=v[1]-u[1];
           const k=Math.min(1,Math.max(0,((q[0]-u[0])*x+(q[1]-u[1])*y)/(x*x+y*y||1)));
           return distance(q,[u[0]+k*x,u[1]+k*y])<2;
       })))continue;
    lights.push(q);occupied.push({at:q,r:2.25});return true;
   }
   return false;
 };
 if(level>0){
   for(const g of p.gaps){
     const line=p.paths.find(l=>l.length>1&&distance(l[l.length-1],g.at)<.1);if(!line)continue;
     let walked=0,found=false;
     for(let i=line.length-1;i>0&&!found&&walked<22;i--){
       const n=distance(line[i],line[i-1]);
       for(let t=Math.max(.25,4-walked);t<n&&walked+t<=22;t+=1)if(offer(line[i],line[i-1],t)){found=true;break;}
       walked+=n;
     }
   }
   if(level>=2)for(const line of p.paths)for(let i=1;i<line.length&&lights.length<64;i++){
      const a=line[i-1],b=line[i],n=distance(a,b);
      for(let t=1;t<n&&lights.length<64;t+=4)offer(a,b,t);
   }
 }
 const items=p.candidates.filter(c=>(c.kind!=="fixture"||keepFixture(c))&&occupied.every(o=>distance(o.at,c.point)>o.r));
 const ready=pads.length===1&&(!d.kind||d.features!==0||items.some(c=>c.id==="lookout"))&&p.gaps.length===d.count&&d.gates.length===d.count&&p.entrances.length===d.count&&
    p.gaps.every(g=>d.gates.includes(g.id)&&p.entrances.some(a=>distance(a,g.at)<.01))&&
    p.openings.length>0&&p.paths.length>0&&!p.conflicts.length&&(!d.kind||p.area>=2000);
 return {site,revision:study[0],kind:d.kind,mode:d.mode,draft:d,ready,width:p.pathWidth,
  paths:p.paths.map(l=>l.map(world)),gates:p.gaps.map(g=>({id:g.id,at:world(g.at),face:faceOf(g)})),
  openings:p.openings,origin:[x,z],rails:p.replacement,guards:p.guards,
  seats:seats.map(world),pads:pads.map(world),lights,items:[...items.map(c=>[c.id,c.kind,...world(c.point)]),...lights.map((q,i)=>["light-"+i,"light",...world(q)])],
  blocked:study[3].filter(c=>c[3]).length,usable:study[3].filter(c=>!c[3]).length};
}

