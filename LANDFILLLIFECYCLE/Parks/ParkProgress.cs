// Landfill Lifecycle park adaptation, modified 2026-12-21. See NOTICE.md and LICENSE.
using System;
namespace LandfillParks514 {
 internal struct ParkProgress {
   internal int Kind, Gates, Seats, Trees, Adults, Shrubs, Fixtures;
   internal bool Paths, Wide;
   static int Points(int n,int limit,int max)=> (int)Math.Round((double)Math.Min(Math.Max(0,n),limit)*max/limit,MidpointRounding.AwayFromZero);
   internal (int attraction,byte leisure) Rate(){
     if(Kind<0||Kind>1)throw new ArgumentOutOfRangeException(nameof(Kind));
     if(!Paths||Gates<1)return (0,0);
     bool nature=Kind==1;
     int cover=Points(Trees,nature?900:80,nature?20:6);
     int mature=Points(Math.Min(Trees,Adults),nature?900:80,nature?14:4);
     int flowers=Points(Shrubs,nature?650:350,nature?6:12);
     int seating=Points(Seats,6,nature?3:8);
     int feature=Points(Fixtures,1,nature?10:4);
     int attraction=(nature?14:10)+cover+mature+flowers+seating+feature+(Gates>=2?2:0);
     int leisure=(nature?7:10)+Points(Seats,6,nature?5:11)+Points(cover+flowers,nature?26:18,nature?6:3)+Points(mature,nature?14:4,nature?3:1)
       +(Gates>=2?2:0)+(Wide?(nature?1:3):0)+Points(Fixtures,1,nature?4:2);
     return (attraction,(byte)leisure);
   }
 }
}

