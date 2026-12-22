using System;
using System.Collections.Generic;
using Game.Simulation;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    public sealed partial class LandfillPreparationSystem
    {
        // Fit across the rail, not along it. A single native grid cell can
        // be wider than the footing, so solve for its interpolation weights.
        // Only adjust previously approved imported fill. Never cut native
        // ground or spread new fill under the unmodified boundary.
        private static int FitDirtFenceFooting(LandfillCornerFinish bank,TerrainHeightData terrain,
            Dictionary<int2,int> units,Dictionary<int2,int> operation,int edge,Func<int2,float> planned)
        {
            var rows=new List<(float residual, KeyValuePair<int2,float>[] terms)>();
            var shifts=new Dictionary<int2,float>();
            float scale=terrain.scale.y;
            var weights=new Dictionary<int2,float>();
            int bends=0;
            void AddRow()
            {
                float residual=0;
                var terms=new List<KeyValuePair<int2,float>>();
                foreach(var pair in weights)
                {
                    residual+=planned(pair.Key)*pair.Value;
                    if(math.abs(pair.Value)<.0001f || !units.TryGetValue(pair.Key,out int u) ||
                        u<=0 || !operation.TryGetValue(pair.Key,out int owner) || owner!=edge+1) continue;
                    terms.Add(pair);
                    shifts[pair.Key]=0;
                }
                if(terms.Count>0) rows.Add((residual,terms.ToArray()));
            }
            for(int i=1;i<bank.Fence.Length;i++)
            {
                float2 a=bank.Fence[i-1],b=bank.Fence[i];
                float length=math.distance(a,b);
                if(length<.01f) continue;
                float2 along=(b-a)/length;
                float2 side=new float2(-along.y,along.x)*.25f;
                int steps=math.clamp((int)math.ceil(length/.5f),1,512);
                for(int j=0;j<=steps;j++)
                {
                    float2 p=math.lerp(a,b,(float)j/steps);
                    weights.Clear();
                    if(!Accumulate(p+side,1f)||!Accumulate(p-side,-1f)) continue;
                    AddRow();
                }
                // At a grid seam a level cross-section can still leave a sharp
                // kink along the rail. Match adjacent longitudinal slopes on
                // both faces of the 98 mm industrial fence. Keep constant grades.
                float2 ga=(a+terrain.offset.xz)*terrain.scale.xz;
                float2 gb=(b+terrain.offset.xz)*terrain.scale.xz;
                for(int axis=0;axis<2;axis++)
                {
                    for(int line=(int)math.floor(math.min(ga[axis],gb[axis]))+1;
                        line<math.max(ga[axis],gb[axis]);line++)
                    {
                        float t=(line-ga[axis])/(gb[axis]-ga[axis]);
                        float reach=math.min(.85f,length*math.min(t,1-t));
                        if(reach<.12f) continue;
                        float2 p=math.lerp(a,b,t);
                        var before=rows.Count;
                        for(int face=-1;face<=1;face+=2)
                        {
                            float2 center=p+side*(face*.19688f);
                            weights.Clear();
                            if(Accumulate(center-along*reach,1.6f) && Accumulate(center,-3.2f) &&
                               Accumulate(center+along*reach,1.6f)) AddRow();
                        }
                        if(rows.Count>before) bends++;
                    }
                }
            }
            // Bounded damped least squares. Protect the designed grade from a
            // single steep outlier and avoid bias towards either travel direction.
            var keys=new List<int2>(shifts.Keys);
            var gradient=new Dictionary<int2,float>();
            var diagonal=new Dictionary<int2,float>();
            foreach(var k in keys) diagonal[k]=.005f;
            foreach(var row in rows)
            {
                float norm=0;
                foreach(var term in row.terms) norm+=math.abs(term.Value);
                foreach(var term in row.terms) diagonal[term.Key]+=norm*math.abs(term.Value);
            }
            for(int pass=0;pass<32;pass++)
            {
                foreach(var k in keys) gradient[k]=.005f*shifts[k];
                foreach(var row in rows)
                {
                    float r=row.residual;
                    foreach(var term in row.terms) r+=term.Value*shifts[term.Key];
                    foreach(var term in row.terms) gradient[term.Key]+=term.Value*r;
                }
                foreach(var k in keys)
                    shifts[k]=math.clamp(shifts[k]-gradient[k]/diagonal[k],
                        math.max(-1.5f,(1-units[k])/scale),math.min(.75f,(2047-units[k])/scale));
            }
            int delta=0,changed=0;
            foreach(var k in keys)
            {
                int d=math.clamp((int)math.round(shifts[k]*scale),1-units[k],2047-units[k]);
                if(d==0) continue;
                units[k]+=d;
                delta+=d;
                changed++;
            }
            Mod.log.Info($"FENCE_FOOTING edge={edge+1} width=0.50 seams={bends} samples={rows.Count} adjusted={changed} soilDeltaUnits={delta}");
            return delta;

            bool Accumulate(float2 pos,float sign)
            {
                float2 grid=(pos+terrain.offset.xz)*terrain.scale.xz;
                var first=(int2)math.floor(grid);
                if(math.any(first<1)||math.any(first>=terrain.resolution.xz-2)) return false;
                var f=grid-first;
                for(int z=0;z<=1;z++)
                for(int x=0;x<=1;x++)
                {
                    var k=first+new int2(x,z);
                    weights.TryGetValue(k,out float old);
                    weights[k]=old+sign*(x==0?1-f.x:f.x)*(z==0?1-f.y:f.y);
                }
                return true;
            }
        }
    }
}
