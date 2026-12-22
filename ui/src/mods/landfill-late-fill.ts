// Absolute native elevations. Reuse the measured closed surface as the
// baseline on every pass, including any later Parks fill.
export type LateSample = {
    x:number; z:number; edge:number; current:number; target:number;
    locked:boolean; corner:boolean;
};

export function quoteLateFill(samples: readonly LateSample[], cellArea:number, heightScale:number) {
    if (![cellArea,heightScale].every(v=>Number.isFinite(v)&&v>0)) throw Error("Invalid terrain scale");
    const unique=new Map<string,LateSample>();
    for(const row of samples){
        const {edge,x,z,current,target}=row;
        if(![edge,x,z,current,target].every(Number.isSafeInteger)||edge<0||current<0||current>65535||target<0||target>65535)
            throw Error("Invalid terrain sample");
        const key=x+","+z, old=unique.get(key);
        if(old && old.current!==current)throw Error("Terrain changed during the survey");
        if(target<current)throw Error("Edge "+(edge+1)+" would cut the existing cover");
        if((old?.locked||row.locked)&&Math.max(old?.target??current,target)>current)
            throw Error("Edge "+(edge+1)+" reaches protected ground");
        if(!old||target>old.target||target===old.target&&row.corner)unique.set(key,{...row,locked:row.locked||!!old?.locked});
        else if(row.locked)old.locked=true;
    }
    let units=0, corners=0, cells=0;
    for(const row of unique.values()){
        const rise=row.target-row.current;
        if(!rise)continue;
        units+=rise; cells++;
        if(row.corner)corners+=rise;
    }
    const placed=units*cellArea/heightScale;
    return {placed,delivery:Math.ceil(placed*115/10)/10,cornerFill:corners*cellArea/heightScale,repairArea:cells*cellArea};
}
