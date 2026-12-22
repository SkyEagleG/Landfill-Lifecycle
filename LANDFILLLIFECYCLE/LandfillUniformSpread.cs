using System;
using System.Collections.Generic;
using System.Linq;
using Game.Simulation;
using Unity.Collections;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    public sealed partial class LandfillPreparationSystem
    {
        // A shared receiver is fitted once, after the final edge and corner cuts.
        // Positive depths use the same native height units as the signed cut ledger.
        private string FitUniformLayer(ref LandfillOutwardGradeCell[] plan, TerrainHeightData grid,
            float2[] ring, FixedList4096Bytes<LandfillGradingMound> mounds, Dictionary<int,long> sources)
        {
            if (sources == null || sources.Count == 0) return "";
            const string failed = "Uniform spread cannot fit the remaining waste with gentle sides. Choose another destination.";
            long volume = sources.Values.Sum();
            if (volume <= 0) return failed;
            var system = World.GetExistingSystemManaged<TerrainSystem>();
            var occupied = plan.ToDictionary(c => c.Pixel);
            float2 min = ring[0], max = ring[0];
            foreach (var p in ring) { min = math.min(min,p); max = math.max(max,p); }
            int2 first = math.max(new int2(1), (int2)math.floor((min+grid.offset.xz)*grid.scale.xz)-1);
            int2 last = math.min(grid.resolution.xz-2, (int2)math.ceil((max+grid.offset.xz)*grid.scale.xz)+1);
            int2 size = last-first+1;
            if (math.any(size < 4) || (long)size.x*size.y > 150000) return failed;
            int w=size.x, n=w*size.y;
            var bottom=new int[n];
            var ceiling=new int[n];
            var heights=new float[n];
            var free=new bool[n];
            var support=new HashSet<int2>();
            foreach (var point in ring) {
                var node=(int2)math.floor((point+grid.offset.xz)*grid.scale.xz);
                support.Add(node); support.Add(node+new int2(1,0)); support.Add(node+new int2(0,1)); support.Add(node+1);
            }
            float clearance=math.length(.5f/grid.scale.xz);
            var tiles=new Dictionary<int2,List<PlatFeature>>();
            int2 Pixel(int i) => first+new int2(i%w,i/w);
            var water=World.GetExistingSystemManaged<WaterSystem>().GetSurfaceData(out var ready);
            ready.Complete();
            if (!water.isCreated || !water.hasDepths) return failed;
            for(int i=0;i<n;i++) {
                int2 pixel=Pixel(i);
                float2 p=(float2)pixel/grid.scale.xz-grid.offset.xz;
                float3 pos=new float3(p.x,0,p.y);
                heights[i]=TerrainUtils.SampleHeight(ref grid,pos);
                bottom[i]=(int)math.round(heights[i]*grid.scale.y);
                ceiling[i]=bottom[i];
                if(occupied.TryGetValue(pixel,out var bank)) { ceiling[i]+=bank.Units; continue; }
                if(i<w || i>=n-w || i%w==0 || i%w==w-1 || support.Contains(pixel) ||
                   !LandfillOutwardCornerGrade.InsideRing(ring,p) || WaterUtils.SampleDepth(ref water,pos)>=.05f) continue;
                bool reserved=false;
                foreach(var m in mounds) if(math.distance(p,m.Center)<=m.Radius+clearance){reserved=true;break;}
                if(reserved)continue;
                int2 key=(int2)math.floor(p/32f);
                if(!tiles.TryGetValue(key,out var nearby)){
                    float2 low=(float2)key*32f;
                    nearby=new List<PlatFeature>();
                    foreach(var f in m_OutwardSurveyFeatures){
                        float pad=clearance+math.max(4f,f.TerrainBlendWidth)+.01f;
                        if(math.all(f.Bounds.max>=low-pad)&&math.all(f.Bounds.min<=low+32f+pad))nearby.Add(f);
                    }
                    tiles.Add(key,nearby);
                }
                if(OutwardSurveyConflict(nearby,p,clearance)!=null)continue;
                free[i]=true;
                ceiling[i]=int.MaxValue/2;
            }
            // Unedited stations can still include the stock sloping bank.
            // Follow the rise inward from each exposed side to the first
            // shoulder break. Never classify a separate interior hill as rim.
            void ProtectBank(int start, int stride, int step)
            {
                if (!free[start] || free[start-stride]) return;
                int i=start;
                while (free[i] && free[i+stride] && bottom[i+stride]-bottom[i]>step) {
                    free[i]=false;
                    ceiling[i]=bottom[i];
                    i+=stride;
                }
            }
            int rimX=(int)math.ceil(grid.scale.y/grid.scale.x/8f);
            int rimZ=(int)math.ceil(grid.scale.y/grid.scale.z/8f);
            for(int i=w;i<n-w;i++){
                ProtectBank(i,1,rimX); ProtectBank(i,w,rimZ);
            }
            for(int i=n-w-1;i>=w;i--){
                ProtectBank(i,-1,rimX); ProtectBank(i,-w,rimZ);
            }
            // Keep one native height step in reserve for quantization.
            int dx=(int)math.floor(grid.scale.y/grid.scale.x/4f)-1;
            int dz=(int)math.floor(grid.scale.y/grid.scale.z/4f)-1;
            if(dx<1 || dz<1)return failed;
            // Both diagonals matter at re-entrant corners. Relax to convergence,
            // including around obstacles that a pair of raster sweeps can miss.
            var queue=new int[n];
            int head=0,tail=0,count=0;
            var queued=new bool[n];
            int diagonal=(int)Math.Sqrt((double)dx*dx+(double)dz*dz);
            void Limit(int i){
                int limit=ceiling[i];
                for(int z=-1;z<=1;z++)for(int x=-1;x<=1;x++){
                    if(x==0&&z==0)continue;
                    limit=Math.Min(limit,ceiling[i+z*w+x]+(x==0?dz:z==0?dx:diagonal));
                }
                if(limit>=ceiling[i])return;
                ceiling[i]=limit;
                if(!queued[i]){queued[i]=true;queue[tail]=i;tail=(tail+1)%n;count++;}
            }
            for(int i=w;i<n-w;i++)if(free[i])Limit(i);
            while(count>0){
                int i=queue[head];head=(head+1)%n;count--;queued[i]=false;
                for(int z=-1;z<=1;z++)for(int x=-1;x<=1;x++){
                    int j=i+z*w+x;
                    if(free[j]&&ceiling[j]>ceiling[i]+Math.Min(dx,dz))Limit(j);
                }
            }
            long Fill(int level){
                long total=0;
                for(int i=0;i<n;i++)if(free[i])total+=Math.Max(0,Math.Min(level,ceiling[i])-bottom[i]);
                return total;
            }
            int lo=bottom.Min(), hi=ceiling.Max();
            if(Fill(hi)<volume)return failed;
            while(hi-lo>1){
                int mid=lo+(hi-lo)/2;
                if(Fill(mid)<=volume)lo=mid;else hi=mid;
            }
            long remainder=volume-Fill(lo);
            var depths=new Dictionary<int2,int>();
            int flat=0;
            for(int i=0;i<n;i++)if(free[i]){
                int target=Math.Min(lo,ceiling[i]);
                if(remainder>0 && ceiling[i]>lo && bottom[i]<=lo){target++;remainder--;}
                if(target<=bottom[i])continue;
                if(target>=lo)flat++;
                depths.Add(Pixel(i),target-bottom[i]);
            }
            if(remainder!=0 || flat<4 || depths.Count==0)return failed;
            var raw=LandfillOutwardTerrainPatch.ReadCells(system,depths.Keys);
            var layer=new List<LandfillOutwardGradeCell>();
            int operation=sources.Keys.Max();
            foreach(var entry in depths){
                int2 q=entry.Key-first;
                layer.Add(new LandfillOutwardGradeCell {Pixel=entry.Key,Units=entry.Value,
                    Height=heights[q.y*w+q.x],RawBefore=raw[entry.Key],Operation=operation,
                    SpreadTop=(byte)(bottom[q.y*w+q.x]+entry.Value>=lo?1:0)});
            }
            string issue=ReviewOutwardGround(layer.ToArray(),default,ref grid,m_OutwardSurveyFeatures,out _,volume,true);
            if(issue.Length!=0)return "Uniform spread. "+issue;
            plan=plan.Concat(layer).ToArray();
            Mod.log.Info($"UNIFORM_SPREAD sources={sources.Count} units={volume} cells={layer.Count} flat={flat} level={lo/grid.scale.y:F3}");
            return "";
        }
    }
}
