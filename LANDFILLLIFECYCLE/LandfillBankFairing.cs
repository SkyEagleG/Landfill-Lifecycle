using System;
using System.Collections.Generic;
using System.Linq;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    // Relax the completed dirt surface, not the fill thickness. A tilted
    // plane has zero residual even when the native ground below it varies.
    internal static class LandfillBankFairing
    {
        internal static void Apply(LandfillOutwardGradeCell[] cells, float2[] ring,
            List<LandfillCornerFinish> surfaces, float3 scale, float3 offset,
            Func<LandfillOutwardGradeCell,bool> cornerEligible=null, double maxChange=1.5)
        {
            if (cells.Length < 9 || scale.y <= 0 || (cornerEligible==null && surfaces.Count == 0)) return;
            var dirt = new HashSet<int>(surfaces.Where(s => s.Dirt).Select(s => s.Node + 1));
            var map = new Dictionary<int2,int>(cells.Length);
            var h = new double[cells.Length];
            for (int i=0; i<cells.Length; i++)
            {
                var c = cells[i];
                int op = c.Operation;
                // Read both faces together. Keep excavation and fill separate.
                if(cornerEligible!=null){
                    map.Add(c.Pixel,i);
                    h[i]=(double)c.Height*scale.y+c.Units;
                    continue;
                }
                // A shared corner is imported dirt only if both faces are dirt.
                if (c.Units <= 0 || op == 0 || !dirt.Contains(Math.Abs(op)) ||
                    (op < 0 && !dirt.Contains(op == -1 ? ring.Length : -op-1))) continue;
                var p = (float2)c.Pixel / scale.xz - offset.xz;
                if (LandfillOutwardCornerGrade.InsideRing(ring,p)) continue;
                map.Add(c.Pixel,i);
                h[i] = (double)c.Height * scale.y + c.Units;
            }
            var neighbors = new int[cells.Length * 4];
            var active = new List<int>();
            int cap = (int)Math.Floor(maxChange * scale.y);
            var limit = new int[cells.Length];
            for (int i=0; i<cells.Length; i++)
            {
                var c=cells[i];
                if (!map.ContainsKey(c.Pixel)) continue;
                if(cornerEligible!=null && (Math.Abs(c.Units)<=1 || !cornerEligible(c))) continue;
                int margin = Math.Min(cap, Math.Min(c.Units-1, ushort.MaxValue-c.RawBefore-c.Units));
                if(cornerEligible!=null){
                    if(c.Units<0)margin=Math.Min(cap,Math.Min(-c.Units-1,c.RawBefore+c.Units));
                    margin=Math.Min(margin,2047-Math.Abs(c.Units));
                }
                if (margin <= 0) continue;
                // Hold the footprint, gaps, crest seam and outer two grid rows.
                bool clear = true;
                int border=cornerEligible==null?2:1;
                for (int y=-border; y<=border && clear; y++)
                for (int x=-border; x<=border; x++)
                    if (!map.ContainsKey(c.Pixel + new int2(x,y))) { clear=false; break; }
                if (!clear) continue;
                neighbors[i*4] = map[c.Pixel+new int2(-1,0)];
                neighbors[i*4+1] = map[c.Pixel+new int2(1,0)];
                neighbors[i*4+2] = map[c.Pixel+new int2(0,-1)];
                neighbors[i*4+3] = map[c.Pixel+new int2(0,1)];
                limit[i]=margin;
                active.Add(i);
            }
            if (active.Count == 0) return;
            var groups = active.GroupBy(i => (cells[i].Operation,cells[i].Units<0)).Select(g=>g.ToArray()).ToArray();
            var delta = new double[cells.Length];
            var next = new double[cells.Length];
            double Level(int index) => h[index]+delta[index];
            double Residual(int i) => .25*(Level(neighbors[4*i])+Level(neighbors[4*i+1])+
                Level(neighbors[4*i+2])+Level(neighbors[4*i+3])) - Level(i);
            double Rms() => Math.Sqrt(active.Sum(i => { double r=Residual(i); return r*r; })/active.Count)/scale.y;
            double before = Rms();
            if (before < .01 && cornerEligible==null) return;
            for (int pass=0; pass<24; pass++)
            {
                foreach (int i in active)
                    next[i] = Math.Max(-limit[i], Math.Min(limit[i],delta[i]+.72*Residual(i)));
                // Project each pass onto the original per-operation soil budget.
                foreach (var group in groups)
                {
                    double sum=0;
                    foreach (int i in group) sum+=next[i];
                    if (Math.Abs(sum)<1e-7) continue;
                    double room=0;
                    foreach (int i in group) room+=limit[i]+Math.Sign(sum)*next[i];
                    foreach (int i in group) next[i]-=sum*(limit[i]+Math.Sign(sum)*next[i])/room;
                }
                var tmp=delta; delta=next; next=tmp;
            }
            // Largest remainders retain exactly the same number of integer units.
            foreach (var group in groups)
            {
                int need=0;
                foreach (int i in group)
                {
                    delta[i]=Math.Max(-limit[i],Math.Min(limit[i],delta[i]));
                    need-=(int)Math.Floor(delta[i]);
                }
                foreach (int i in group.OrderByDescending(k=>delta[k]-Math.Floor(delta[k])))
                {
                    delta[i]=Math.Floor(delta[i])+(need-- > 0 ? 1 : 0);
                    if (Math.Abs(delta[i])>limit[i]) return;
                }
                if (group.Sum(i=>(long)delta[i]) != 0) return;
            }
            double after=Rms();
            if (!(after < before)) return;
            int count=0;
            foreach (int i in active)
            {
                if (delta[i]==0) continue;
                cells[i].Units+=(int)delta[i];
                count++;
            }
            Mod.log.Info($"BANK_FAIRING join={cornerEligible!=null} eligible={active.Count} adjusted={count} cutsAdjusted={active.Count(i=>cells[i].Units<0&&delta[i]!=0)} operations={groups.Length} netUnitsEach=0 rmsMetres={before:F4}->{after:F4}");
        }
    }
}
