// Landfill Lifecycle park adaptation, modified 2026-12-21. See NOTICE.md and LICENSE.
using System;
namespace LandfillParks514 {
 // A passing pedestrian only counts with the same park target and continuous lane samples.
 public sealed class Crossing {
    public float last;
    public int frame, gate;
    public bool arrived;
    public int Observe(int tick,float x,float length,bool aimed,bool lane,bool openings,float gateAt=.2f) {
        if(!aimed || !lane || !openings || tick<=frame || tick-frame>8 || Math.Abs(x-last)>4f) {
            gate=0; arrived=false; frame=0;
        }
        if(!aimed || !lane || !openings) return 0;
        if(frame>0 && gate==0) {
            if(last<length*gateAt && x>=length*gateAt) gate=1;
            if(last>length*(1-gateAt) && x<=length*(1-gateAt)) gate=2;
        }
        frame=tick; last=x;
        if(gate!=0 && !arrived && (Math.Abs(x-length*.4f)<1.5f || Math.Abs(x-length*.6f)<1.5f)) {
            arrived=true; return gate;
        }
        return 0;
    }
 }
}

