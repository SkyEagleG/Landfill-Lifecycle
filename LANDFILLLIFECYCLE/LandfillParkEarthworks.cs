using System;
using System.Collections.Generic;
using System.Linq;
using Colossal.Serialization.Entities;
using Game.Simulation;
using Unity.Entities;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    // Pixel coordinates are paired with the corresponding LandfillParkRevision.
    // Before is the untouched survey. Cap is measured AFTER the last cover.
    [InternalBufferCapacity(0)]
    public struct ParkTerrainLevel:IBufferElementData,ISerializable
    {
        internal int Revision;
        internal int2 Pixel;
        internal ushort Before,Cap,Conversion;
        internal int Block;
        public void Serialize<T>(T w) where T:IWriter
        {w.Write(Revision);w.Write(Pixel);w.Write(Before);w.Write(Cap);w.Write(Conversion);w.Write(Block);}
        public void Deserialize<T>(T r) where T:IReader
        {r.Read(out Revision);r.Read(out Pixel);r.Read(out Before);r.Read(out Cap);r.Read(out Conversion);r.Read(out Block);}
    }

    [InternalBufferCapacity(0)]
    public struct LandfillLowFillSample:IBufferElementData,ISerializable
    {
        internal int Revision;
        internal int2 Pixel;
        internal ushort Height;
        public void Serialize<T>(T w) where T:IWriter {w.Write(Revision);w.Write(Pixel);w.Write(Height);}
        public void Deserialize<T>(T r) where T:IReader {r.Read(out Revision);r.Read(out Pixel);r.Read(out Height);}
    }

    internal static class ParkEarthworks
    {
        internal enum Shape { FlatPad, CentralHill, RollingHills }
        internal sealed class Quote
        {
            internal ParkTerrainLevel[] Levels;
            internal string Reason="";
            internal double SoilM3,OrderM3,Cost;
            internal float WidthM;
            internal int Hills;
            internal int2 Center;
            internal bool Available=>Reason.Length==0;
        }

        // Square pad with cardinal-grid orientation. Require the entire pad,
        // including gaps, to fit below the permissible fill envelope. Diagonal
        // motion uses a conservative slope multiplier for the eight-way stencil.
        internal static Quote Calculate(ParkTerrainLevel[] source,float3 scale,Shape shape,
            float run=5,float maxLift=8,float minimumWidth=24,int hills=3,double looseFactor=1.15,double unitPrice=0, int tool=0, (float2 center,float radius)[] mounds=null, HashSet<int2> spreadTop=null)
        {
            if(source.Length==0 || !math.all(math.isfinite(scale)) || math.any(scale<=0) ||
               !float.IsFinite(run+maxLift+minimumWidth)||run<2||maxLift<=0||minimumWidth<=0||
               hills<1||hills>16||looseFactor<1||unitPrice<0||!double.IsFinite(looseFactor+unitPrice)||
               !Enum.IsDefined(typeof(Shape),shape)) throw new ArgumentException("Invalid Parks earthwork parameters");
            var q=new Quote{Levels=(ParkTerrainLevel[])source.Clone()};
            var map=new Dictionary<int2,int>();
            float2 cell=1f/scale.xz;
            float pitch=math.cmin(cell);
            int count=source.Length;
            var ceiling=new int[count];var level=new int[count];
            float2 center=0;
            for(int i=0;i<count;i++)
            {
                var v=source[i];map.Add(v.Pixel,i);center+=v.Pixel;
                // The approved conversion is also a floor on subsequent quotes.
                level[i]=Math.Max((int)v.Cap,v.Conversion);
                ceiling[i]=v.Block==0?Math.Max(level[i],math.min(65535,v.Cap+(int)math.floor(maxLift*scale.y))):level[i];
                q.Levels[i].Conversion=(ushort)level[i];
            }
            center/=count;
            var dirs=new List<(int2 step,int rise)>();
            for(int z=-1;z<=1;z++)for(int x=-1;x<=1;x++)if(x!=0||z!=0)
            {
                int2 d=new int2(x,z);
                dirs.Add((d,(int)math.floor(math.length((float2)d*cell)*scale.y*.92f/run)));
            }
            // Propagate maximum permitted elevation in from every protected
            // sample and from the site boundary. Existing slopes are never cut.
            var queue=new int[count];int head=0,tail=0,size=0;var pending=new bool[count];
            void Push(int i){if(!pending[i]){pending[i]=true;queue[tail]=i;tail=(tail+1)%count;size++;}}
            for(int i=0;i<count;i++)
            {
                if(dirs.Any(d=>!map.ContainsKey(source[i].Pixel+d.step))) ceiling[i]=level[i];
                Push(i);
            }
            void Spread(bool limit)
            {
                while(size>0)
                {
                    int i=queue[head];head=(head+1)%count;size--;pending[i]=false;
                    foreach(var d in dirs)
                    {
                        if(!map.TryGetValue(source[i].Pixel+d.step,out int j)) continue;
                        if(limit)
                        {
                            int h=math.max(level[j],ceiling[i]+d.rise);
                            if(h<ceiling[j]){ceiling[j]=h;Push(j);}
                        }
                        else
                        {
                            int h=level[i]-d.rise;
                            if(h>level[j] && h<=ceiling[j]){level[j]=h;Push(j);}
                        }
                    }
                }
            }
            Spread(true);
            var baseline=(int[])level.Clone();
            if(tool!=0)
            {
                // Treat the last conversion as a floor. Never cut the cap or its pads.
                var pads = new HashSet<int>();
                if(tool==2 && spreadTop!=null)
                    for(int i=0;i<count;i++)if(spreadTop.Contains(source[i].Pixel))pads.Add(i);
                foreach(var m in mounds)
                {
                    int summit=0;
                    for(int i=0;i<count;i++)
                        if(math.distance((float2)source[i].Pixel*cell,m.center)<=m.radius*.38f)
                            summit=Math.Max(summit,baseline[i]);
                    var top=new List<int>();
                    for(int i=0;i<count;i++){
                        float d=math.distance((float2)source[i].Pixel*cell,m.center);
                        if(d<=m.radius*.8f && summit-baseline[i]<=.08*scale.y)top.Add(i);
                        if(tool!=1 || d<.47f*m.radius || d>=1.65f*m.radius || source[i].Block!=0)continue;
                        // Round the foot with a smooth shoulder that fades to zero.
                        float u=math.saturate((d/m.radius-.47f)/1.18f);
                        float lift=math.min(2.5f,m.radius*.055f)*16*u*u*(1-u)*(1-u);
                        level[i]=Math.Max(level[i],Math.Min(ceiling[i],Math.Min(summit,baseline[i]+(int)(lift*scale.y))));
                    }
                    if(top.Count>=3)foreach(int i in top)pads.Add(i);
                }
                if(tool==1 && mounds.Length==0){q.Reason="This site has no recorded waste mounds.";return q;}
                if(tool==1||tool==2){
                    foreach(int i in pads)ceiling[i]=level[i]=baseline[i];
                    foreach(int i in pads)Push(i);
                    Spread(true);
                    for(int i=0;i<count;i++)level[i]=Math.Min(level[i],ceiling[i]);
                }
                if(tool==2||tool==3){
                    // Highest common level supported by an interior area,
                    // excluding isolated peaks and preserving the approach slopes.
                    var viable=Enumerable.Range(0,count).Where(i=>source[i].Block==0 && ceiling[i]>baseline[i]).ToArray();
                    if(viable.Length==0){q.Reason="No eligible interior.";return q;}
                    int target=viable.Select(i=>ceiling[i]).OrderByDescending(v=>v).ElementAt(Math.Min(viable.Length-1,Math.Max(1,viable.Length/2)));
                    target=Math.Min(target,viable.Max(i=>baseline[i]));
                    if(tool==2 && pads.Count>0)target=Math.Min(target,pads.Min(i=>baseline[i]));
                    for(int i=0;i<count;i++)level[i]=Math.Max(level[i],Math.Min(target,ceiling[i]));
                }
                if(tool==4){
                    var peaks=new List<float2>();
                    float radius=run*maxLift*1.7f;
                    for(int k=0;k<hills;k++){
                        int pick=-1;float best=float.MinValue;
                        for(int i=0;i<count;i++){
                            float2 p=(float2)source[i].Pixel*cell;
                            if(ceiling[i]-baseline[i]<.75f*maxLift*scale.y ||
                                mounds.Any(m=>math.distance(m.center,p)<radius+m.radius) ||
                                peaks.Any(a=>math.distance(a,p)<radius*1.6f))continue;
                            float score=(ceiling[i]-baseline[i])/scale.y-.002f*math.length(p-center*cell);
                            if(score>best){pick=i;best=score;}
                        }
                        if(pick<0)break;
                        var summit=(float2)source[pick].Pixel*cell;
                        peaks.Add(summit);
                        for(int i=0;i<count;i++){
                            var d=((float2)source[i].Pixel*cell-summit)/radius;
                            d.x+=.14f*math.sin(2*d.y+k)*d.y;
                            d.y*=1.12f;
                            float u=math.saturate(1-math.length(d));
                            int lift=(int)(scale.y*maxLift*.8f*u*u*(3-2*u));
                            level[i]=Math.Max(level[i],Math.Min(baseline[i]+lift,ceiling[i]));
                        }
                    }
                    q.Hills=peaks.Count;
                }
                for(int i=0;i<count;i++)if(level[i]>baseline[i])Push(i);
            }
            else if(shape==Shape.FlatPad)
            {
                // Largest complete square on the recorded grid. A larger
                // square can never become valid again after a failed ring.
                int best=0,top=0;float score=float.MaxValue;
                foreach(var sample in source)
                {
                    if(sample.Block!=0)continue;
                    int floor=0,roof=65535;bool ok=true;
                    float d=math.lengthsq(((float2)sample.Pixel-center)*cell);
                    for(int r=0;ok;r++)
                    {
                        void Check(int x,int z)
                        {
                            if(!map.TryGetValue(sample.Pixel+new int2(x,z),out int j)||source[j].Block!=0){ok=false;return;}
                            floor=math.max(floor,level[j]);roof=math.min(roof,ceiling[j]);if(floor>roof)ok=false;
                        }
                        for(int x=-r;x<=r&&ok;x++){Check(x,-r);if(r>0)Check(x,r);}
                        for(int z=1-r;z<r&&ok;z++){Check(-r,z);Check(r,z);}
                        if(ok && (r>best||r==best&&d<score)){best=r;score=d;q.Center=sample.Pixel;top=floor;}
                    }
                }
                q.WidthM=best*2*pitch;
                if(q.WidthM<minimumWidth){q.Reason=best==0?"No continuous pad":"Pad is below minimum width";return q;}
                for(int i=0;i<count;i++)if(math.cmax(math.abs(source[i].Pixel-q.Center))<=best)
                {level[i]=top;Push(i);}
            }
            else
            {
                var peaks=new List<int2>();
                int wanted=shape==Shape.CentralHill?1:hills;
                float radius=run*maxLift;
                for(int k=0;k<wanted;k++)
                {
                    int best=-1;float score=float.MaxValue;
                    for(int i=0;i<count;i++)
                    {
                        int2 p=source[i].Pixel;
                        if(ceiling[i]-level[i]<maxLift*scale.y*.6f || peaks.Any(a=>math.length((float2)(a-p)*cell)<radius*1.5f)) continue;
                        float d=math.length(((float2)p-center)*cell);
                        if(shape==Shape.CentralHill && d>radius)continue;
                        float cost=d+(maxLift-(ceiling[i]-level[i])/scale.y)*run;
                        if(cost<score){best=i;score=cost;}
                    }
                    if(best<0){q.Reason="Insufficient protected interior for the requested hills";return q;}
                    peaks.Add(source[best].Pixel);level[best]=ceiling[best];Push(best);
                }
                q.Center=peaks[0];q.Hills=peaks.Count;
            }
            Spread(false);
            long units=0;
            for(int i=0;i<count;i++)
            {
                if(level[i]<baseline[i]||level[i]>ceiling[i]||source[i].Block!=0&&level[i]!=baseline[i])
                    throw new InvalidOperationException("Park fill outside envelope");
                q.Levels[i].Conversion=checked((ushort)level[i]);
                units+=level[i]-baseline[i];
            }
            q.SoilM3=units/((double)scale.x*scale.y*scale.z);
            q.OrderM3=Math.Ceiling(q.SoilM3*looseFactor*10)/10;
            q.Cost=q.OrderM3*unitPrice;
            return q;
        }
    }

    public partial class LandfillSurfacePrototype
    {
        internal bool SaveParkConversionDesign(Entity site,ParkEarthworks.Quote quote,bool reset=false)
        {
            if(quote==null||!quote.Available||!EM.HasBuffer<ParkTerrainLevel>(site)||
               m_Closure.GetPhase(site)!=LandfillLifecyclePhase.Closed||!EM.HasBuffer<LandfillParkRevision>(site))return false;
            var history=EM.GetBuffer<LandfillParkRevision>(site,true);
            if(history.Length==0)return false;
            var h=history[history.Length-1];
            var rows=EM.GetBuffer<ParkTerrainLevel>(site);
            if(rows.Length!=quote.Levels.Length||rows.Length==0||h.Area!=Source(site))return false;
            for(int i=0;i<rows.Length;i++)
            {
                var a=rows[i];var b=quote.Levels[i];
                if(a.Revision!=h.Revision||a.Revision!=b.Revision||math.any(a.Pixel!=b.Pixel)||
                   a.Cap!=b.Cap||a.Before!=b.Before||a.Block!=b.Block||b.Conversion<a.Cap||
                   (reset?b.Conversion!=a.Cap:b.Conversion<a.Conversion)||a.Block!=0&&b.Conversion!=a.Conversion)return false;
            }
            for(int i=0;i<rows.Length;i++)rows[i]=quote.Levels[i];
            return true;
        }

        private void CaptureCapForParks(Entity site,Entity area)
        {
            if(!EM.HasBuffer<LandfillParkRevision>(site))return;
            var records=EM.GetBuffer<LandfillParkRevision>(site,true);
            if(records.Length==0)return;
            var h=records[records.Length-1];
            if(h.Area!=area||!ValidParkRange<LandfillParkSample>(site,h.Samples)||
               !EM.HasComponent<LandfillPreparationProject>(site)||EM.GetComponentData<LandfillPreparationProject>(site).Revision!=h.Revision)return;
            var terrain=m_Terrain.GetHeightData(waitForPending:true);
            if(!terrain.isCreated||math.any(terrain.scale!=h.Scale)||math.any(terrain.offset!=h.Offset))return;
            var samples=EM.GetBuffer<LandfillParkSample>(site,true);
            var levels=new ParkTerrainLevel[h.Samples.y];
            for(int k=0;k<levels.Length;k++)
            {
                var s=samples[h.Samples.x+k];
                var raw=terrain.heights[s.Pixel.y*terrain.resolution.x+s.Pixel.x];
                levels[k]=new ParkTerrainLevel{Pixel=s.Pixel,Revision=h.Revision,Before=s.Before,Cap=raw,Conversion=raw,Block=s.Restrictions};
            }
            var b=EM.HasBuffer<ParkTerrainLevel>(site)?EM.GetBuffer<ParkTerrainLevel>(site):EM.AddBuffer<ParkTerrainLevel>(site);
            b.Clear();foreach(var v in levels)b.Add(v);
            if(EM.HasBuffer<LandfillLowFillSample>(site))EM.GetBuffer<LandfillLowFillSample>(site).Clear();
            Mod.log.Info($"PARK_CAP_CAPTURE site={site} revision={h.Revision} levels={levels.Length} clear={levels.Count(v=>v.Block==0)}");
            // Avoid holding the simulation thread during the suitability study.
            System.Threading.Tasks.Task.Run(()=>
            {
                try
                {
                    foreach(ParkEarthworks.Shape type in Enum.GetValues(typeof(ParkEarthworks.Shape)))
                    {
                        var q=ParkEarthworks.Calculate(levels,h.Scale,type);
                        Mod.log.Info($"PARK_STUDY revision={h.Revision} shape={type} usable={q.Available} padM={q.WidthM:F1} hills={q.Hills} fillM3={q.SoilM3:F1} orderM3={q.OrderM3:F1} reason={q.Reason}");
                    }
                }
                catch(Exception ex){Mod.log.Warn("Parks study: "+ex.Message);}
            });
        }
    }
}
