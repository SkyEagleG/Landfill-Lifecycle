// Landfill Lifecycle park adaptation, modified 2026-12-21. See NOTICE.md and LICENSE.
using System;
using System.Collections.Generic;
using System.Globalization;
namespace LandfillParks514 {
 internal sealed class Layout {
    public readonly int Key; public float Offset=>Key==3?5:0;
    public readonly float Gate, HalfWidth, Gap, Seat;
    Layout(int key,float gate,float halfWidth,float gap,float seat){
      Key=key;Gate=gate;HalfWidth=halfWidth;Gap=gap;Seat=seat;
    }
    public static readonly Layout[] Catalog={
       new Layout(1,.20f,8,3,.31f),new Layout(2,.25f,9,3.5f,.36f),new Layout(3,.15f,7,2.5f,.26f),new Layout(4,.20f,8,3,.31f),new Layout(5,.25f,9,3.5f,.36f)
    };
    internal struct Spec {public int Id,Key;public float Depth;}
    public static List<Spec> Parse(IEnumerable<string> lines){
       var ids=new HashSet<int>();var result=new List<Spec>();
       foreach(var line in lines){
          if(string.IsNullOrWhiteSpace(line))continue;
          var f=line.Split(',');
          if(f.Length!=3||!int.TryParse(f[0],out int id)||id<=0||!ids.Add(id)||
             !int.TryParse(f[1],out int key)||!Array.Exists(Catalog,l=>l.Key==key)||
             !float.TryParse(f[2],NumberStyles.Float,CultureInfo.InvariantCulture,out float d)||
             !(d>=(result.Count==0?19:22)&&d<=34))throw new ArgumentException("Invalid park plan");
          result.Add(new Spec{Id=id,Key=key,Depth=d});
       }
       if(result.Count==0)throw new ArgumentException("Empty plan");
       return result;
    }
 }
}
