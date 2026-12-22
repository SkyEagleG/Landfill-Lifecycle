using System;
using Colossal.Serialization.Entities;
using Unity.Entities;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    internal enum PreparationPhase { Surveyed, Running, Paused, Ready, Committed }
    internal enum PreparationDesign { KeepGrade, Interior, InnerRim }

    public struct LandfillPreparationOutline : IBufferElementData, ISerializable
    {
        public float3 Position;
        public void Serialize<T>(T writer) where T : IWriter => writer.Write(Position);
        public void Deserialize<T>(T reader) where T : IReader => reader.Read(out Position);
    }

    public struct LandfillPreparationProject : IComponentData, ISerializable
    {
        internal Entity Area;
        internal float AreaM2, CellAreaM2;
        internal long Waste, Capacity;
        internal float3 Cut, Interior, InnerRim;
        internal float InteriorCapArea, RimCapArea;
        internal int InteriorUnits, RimUnits;
        internal int CutWork, InteriorWork, RimWork;
        internal int Revision, QuotedRevision;
        internal uint WorkRemainder;
        internal PreparationPhase Phase;
        internal PreparationDesign Design, QuotedDesign;
        internal int DeliveryPercent;
        internal float DeliveryArea;
        internal bool CoverQueued;
        internal double AcceptedReworkEstimate;

        internal int TargetUnits(PreparationDesign design) =>
            design == PreparationDesign.Interior ? InteriorUnits :
            design == PreparationDesign.InnerRim ? RimUnits : 0;

        internal double CoverArea(PreparationDesign design) =>
            design == PreparationDesign.Interior ? InteriorCapArea :
            design == PreparationDesign.InnerRim ? RimCapArea : AreaM2;

        internal PreparationQuote Quote(PreparationDesign design)
        {
            int units = TargetUnits(design);
            int fillInterior = design == PreparationDesign.Interior ? units : 0;
            int fillRim = design == PreparationDesign.InnerRim ? units : 0;
            int left = Math.Max(0, CutWork + units) + Math.Max(0, InteriorWork - fillInterior) +
                Math.Max(0, RimWork - fillRim);
            int movedAgain = Math.Max(Math.Max(0, -CutWork - units),
                Math.Max(0, InteriorWork - fillInterior) + Math.Max(0, RimWork - fillRim));
            double area = CoverArea(design);
            double stock = DeliveryArea * DeliveryPercent / 100d;
            return new PreparationQuote(left, movedAgain, area, stock);
        }

        internal void Advance(int units)
        {
            int moved = Math.Min(units, Quote(Design).RemainingUnits);
            if (moved == 0) return;
            int target = TargetUnits(Design);
            int targetInterior = Design == PreparationDesign.Interior ? target : 0;
            int targetRim = Design == PreparationDesign.InnerRim ? target : 0;
            // Reverse recorded work before opening new cells, pairing the same quantity on each side.
            int take = moved;
            MoveToward(ref InteriorWork, targetInterior, -1, ref take);
            MoveToward(ref RimWork, targetRim, -1, ref take);
            MoveToward(ref CutWork, -target, -1, ref take);
            int place = moved;
            MoveToward(ref CutWork, -target, 1, ref place);
            MoveToward(ref InteriorWork, targetInterior, 1, ref place);
            MoveToward(ref RimWork, targetRim, 1, ref place);
            if (DeliveryPercent == 0)
            {
                DeliveryArea = (float)CoverArea(Design);
                DeliveryPercent = 25;
            }
            if (Quote(Design).RemainingUnits == 0) Phase = PreparationPhase.Ready;
        }

        private static void MoveToward(ref int current, int target, int direction, ref int budget)
        {
            int units = Math.Min(budget, Math.Max(0, direction * (target - current)));
            current += direction * units;
            budget -= units;
        }

        public void Serialize<T>(T writer) where T : IWriter
        {
            writer.Write(Area);
            writer.Write(AreaM2); writer.Write(CellAreaM2);
            writer.Write(Waste); writer.Write(Capacity);
            writer.Write(Cut); writer.Write(Interior); writer.Write(InnerRim);
            writer.Write(InteriorCapArea); writer.Write(RimCapArea);
            writer.Write(InteriorUnits); writer.Write(RimUnits);
            writer.Write(CutWork); writer.Write(InteriorWork); writer.Write(RimWork);
            writer.Write(Revision); writer.Write(QuotedRevision);
            writer.Write(WorkRemainder);
            writer.Write((int)Phase); writer.Write((int)Design); writer.Write((int)QuotedDesign);
            writer.Write(DeliveryPercent); writer.Write(DeliveryArea);
            writer.Write(CoverQueued); writer.Write(AcceptedReworkEstimate);
        }

        public void Deserialize<T>(T reader) where T : IReader
        {
            reader.Read(out Area);
            reader.Read(out AreaM2); reader.Read(out CellAreaM2);
            reader.Read(out Waste); reader.Read(out Capacity);
            reader.Read(out Cut); reader.Read(out Interior); reader.Read(out InnerRim);
            reader.Read(out InteriorCapArea); reader.Read(out RimCapArea);
            reader.Read(out InteriorUnits); reader.Read(out RimUnits);
            reader.Read(out CutWork); reader.Read(out InteriorWork); reader.Read(out RimWork);
            reader.Read(out Revision); reader.Read(out QuotedRevision);
            reader.Read(out WorkRemainder);
            reader.Read(out int phase); reader.Read(out int design); reader.Read(out int quoted);
            Phase = (PreparationPhase)phase;
            Design = (PreparationDesign)design;
            QuotedDesign = (PreparationDesign)quoted;
            reader.Read(out DeliveryPercent); reader.Read(out DeliveryArea);
            reader.Read(out CoverQueued); reader.Read(out AcceptedReworkEstimate);
        }
    }

    internal readonly struct PreparationQuote
    {
        internal readonly int RemainingUnits, ReworkUnits;
        internal readonly double CoverArea, StockArea;
        internal double ReworkCost => ReworkUnits * 0.4d;
        internal double EstimatedWorkCost => RemainingUnits * 0.8d + ReworkCost;
        internal double OutstandingArea => Math.Max(0d, CoverArea - StockArea);

        internal PreparationQuote(int remainingUnits, int reworkUnits, double coverArea, double stockArea)
        {
            RemainingUnits = remainingUnits;
            ReworkUnits = reworkUnits;
            CoverArea = coverArea;
            StockArea = stockArea;
        }
    }
}
