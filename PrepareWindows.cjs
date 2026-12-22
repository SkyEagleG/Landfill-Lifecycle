const fs=require("fs"),path=require("path"),assert=require("assert");
const file="LANDFILLLIFECYCLE_win_x86_64.dll";
const src=fs.readFileSync(path.join(process.argv[2],file)),dest=path.join(process.argv[3],file);
const u=i=>src.readUInt32LE(i),h=i=>src.readUInt16LE(i);
const pe=u(60),op=pe+24,sections=op+h(pe+20);
assert(u(pe)===0x4550&&h(op)===523&&u(op+64)===0&&u(op+144)===0&&u(op+148)===0);
function offset(rva){for(let i=0;i<h(pe+6);i++){const sec=sections+40*i,delta=rva-u(sec+12);if(delta>=0&&delta<u(sec+16))return u(sec+20)+delta}throw Error("invalid RVA")}
let count=0;const output=Buffer.from(src);
for(let i=0;i<u(op+164);i+=28){
 const d=offset(u(op+160))+i;if(u(d+12)!==2)continue;
 const cv=u(d+24),end=cv+u(d+16),start=cv+24;
 assert(cv===offset(u(d+20))&&end<=src.length&&src.toString('ascii',cv,cv+4)==='RSDS');
 const zero=src.indexOf(0,start);assert(zero>=start&&zero<end);
 const original=src.toString('utf8',start,zero),name=path.win32.basename(original);
 assert(name==='LANDFILLLIFECYCLE_win_x86_64.pdb');
 output.fill(0,start,zero);output.write(name,start,name.length,'ascii');count++;
}
assert(count===1);
let executable=0;
for(let i=0;i<h(pe+6);i++){const s=sections+40*i;if(u(s+36)&0x20000000){const pos=u(s+20),end=pos+u(s+16);assert(end<=src.length&&output.subarray(pos,end).equals(src.subarray(pos,end)));executable++}}
assert(executable>0&&output.length===src.length);
for(const b of [output,...fs.readdirSync(process.argv[3]).filter(n=>n!==file).map(n=>fs.readFileSync(path.join(process.argv[3],n)))]){
 for(const str of [b.toString("utf8"),b.toString("utf16le"),b.subarray(1).toString("utf16le")])assert(!/[a-z]:[\\/]+Users|github_pat_|PRIVATE KEY-----/i.test(str));
}
fs.writeFileSync(dest,output);assert(fs.readFileSync(dest).equals(output));console.log("Verified",executable,"executable sections unchanged. Path scan passed.");
