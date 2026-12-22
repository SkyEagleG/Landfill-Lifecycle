using System;
using System.Linq;
using System.Text;
using System.Globalization;
using Unity.Mathematics;
using Unity.Entities;

namespace LANDFILLLIFECYCLE
{
    // V5.14 read-only renderer. Capture on the game thread. Study and render
    // from the copies off-thread. No file writes or grading UI dependency.
    internal sealed class ParkHeightmap
    {
        internal enum Layer { Original, Graded, Capped, Conversion, AddedSoil, Placement }
        internal LandfillParkSample[] Grades;
        internal ParkTerrainLevel[] Levels;
        internal LandfillParkRevision Header;

        internal string Render(Layer layer, ParkEarthworks.Quote proposal=null, float maxGradePercent=5)
        {
            var levels=proposal?.Levels??Levels;
            if(levels.Length==0||levels.Length!=Grades.Length||levels.Length!=Levels.Length||
               proposal!=null&&!proposal.Available||!float.IsFinite(maxGradePercent)||maxGradePercent<0)
                throw new ArgumentException("No valid Parks study");
            var scale=Header.Scale;
            int x0=levels.Min(v=>v.Pixel.x),z0=levels.Min(v=>v.Pixel.y);
            int w=levels.Max(v=>v.Pixel.x)-x0+1,h=levels.Max(v=>v.Pixel.y)-z0+1;
            var index=levels.Select((v,i)=>(v.Pixel,i)).ToDictionary(v=>v.Pixel,v=>v.i);
            int lo=int.MaxValue,hi=int.MinValue;
            var values=new int[levels.Length];
            for(int i=0;i<levels.Length;i++){
                var p=levels[i];var a=Levels[i];
                if(p.Revision!=Header.Revision||a.Revision!=p.Revision||math.any(p.Pixel!=Grades[i].Pixel)||
                   math.any(p.Pixel!=a.Pixel)||p.Before!=Grades[i].Before||a.Before!=p.Before||
                   a.Cap!=p.Cap||p.Conversion<p.Cap||p.Conversion<a.Conversion||p.Block!=a.Block||
                   p.Block!=0&&p.Conversion!=a.Conversion)throw new InvalidOperationException("Stale Parks study");
                int v=layer==Layer.Original?p.Before:layer==Layer.Graded?Grades[i].After:
                    layer==Layer.Capped?p.Cap:layer==Layer.AddedSoil?p.Conversion-p.Cap:p.Conversion;
                values[i]=v;lo=Math.Min(lo,v);hi=Math.Max(hi,v);
            }
            // Candidate footprint only. Missing neighbors, holes and protected
            // samples cannot be marked green. Building-specific rules come later.
            int Placement(int i){
                var p=levels[i];if(p.Block!=0)return 0;
                bool steep=false;
                for(int x=-1;x<=1;x++)for(int z=-1;z<=1;z++){
                    if(x==0&&z==0)continue;
                    var d=new int2(x,z);
                    if(!index.TryGetValue(p.Pixel+d,out int j)||levels[j].Block!=0)return 0;
                    if(100f*Math.Abs(levels[j].Conversion-p.Conversion)>maxGradePercent*scale.y*
                        math.length((float2)d/scale.xz))steep=true;
                }
                return steep?1:2;
            }
            string[] colors=layer==Layer.Placement?new[]{"#783a52","#efb267","#35b88a"}:
                new[]{"#193463","#285579","#327b90","#339998","#67b89a","#accc98","#e3d691","#ffeebd"};
            var paths=colors.Select(_=>new StringBuilder()).ToArray();
            for(int i=0;i<levels.Length;i++){
                int k=layer==Layer.Placement?Placement(i):(values[i]-lo)*(colors.Length-1)/Math.Max(1,hi-lo);
                paths[k].Append('M').Append(levels[i].Pixel.x-x0).Append(' ').Append(levels[i].Pixel.y-z0).Append("h1v1h-1Z");
            }
            string F(float n)=>n.ToString("0.##",CultureInfo.InvariantCulture);
            float y0=layer==Layer.AddedSoil?0:Header.Offset.y;
            var legend=layer==Layer.Placement?"Protected / edge      Too steep      Candidate up to "+F(maxGradePercent)+"%":
                F(lo/scale.y-y0)+" m    low to high    "+F(hi/scale.y-y0)+" m";
            var svg=new StringBuilder($"<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 640 520'><rect width='640' height='520' fill='#13202b'/><g fill='white' font-family='sans-serif'><text x='24' y='32' font-size='19'>Parks / {layer}   ·   Revision {Header.Revision}</text><text x='24' y='499' font-size='15'>{legend}</text></g>");
            float ratio=(w/scale.x)/(h/scale.z);
            float width=Math.Min(592f,390*ratio),height=width/ratio;
            svg.Append($"<svg x='{F(320-width/2)}' y='{F(244-height/2)}' width='{F(width)}' height='{F(height)}' viewBox='0 0 {w} {h}' preserveAspectRatio='none' shape-rendering='crispEdges'>");
            for(int i=0;i<colors.Length;i++)if(paths[i].Length>0)svg.Append($"<path fill='{colors[i]}' d='{paths[i]}'/>");
            svg.Append("</svg>");
            for(int i=0;i<colors.Length;i++)svg.Append($"<rect x='{24+i*570/colors.Length}' y='458' width='{570/colors.Length}' height='13' fill='{colors[i]}'/>");
            return svg.Append("</svg>").ToString();
        }
    }

    public partial class LandfillSurfacePrototype
    {
        internal ParkHeightmap ReadParkHeightmap(Entity site)
        {
            if(!EM.HasBuffer<LandfillParkRevision>(site)||!EM.HasBuffer<ParkTerrainLevel>(site)||
                !EM.HasComponent<LandfillPreparationProject>(site))return null;
            var list=EM.GetBuffer<LandfillParkRevision>(site,true);
            if(list.Length==0)return null;
            var h=list[list.Length-1];
            if(h.Area!=Source(site)||h.Revision!=EM.GetComponentData<LandfillPreparationProject>(site).Revision||
               !ValidParkRange<LandfillParkSample>(site,h.Samples))return null;
            var samples=EM.GetBuffer<LandfillParkSample>(site,true);
            var levels=EM.GetBuffer<ParkTerrainLevel>(site,true);
            if(levels.Length!=h.Samples.y||levels.Length==0)return null;
            var map=new ParkHeightmap{Header=h,Grades=new LandfillParkSample[levels.Length],Levels=new ParkTerrainLevel[levels.Length]};
            for(int i=0;i<levels.Length;i++){
                var s=samples[h.Samples.x+i];var v=levels[i];
                if(v.Revision!=h.Revision||math.any(s.Pixel!=v.Pixel)||v.Before!=s.Before)return null;
                map.Grades[i]=s;map.Levels[i]=v;
            }
            return map;
        }
    }
}
