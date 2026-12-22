using System;
using Colossal.Serialization.Entities;
using Unity.Entities;

namespace LANDFILLLIFECYCLE
{
    internal struct LandfillMaterialAmounts
    {
        internal int Topsoil, Aggregate, Panels;

        private static int Quantity(double value) => (int)Math.Min(int.MaxValue, Math.Max(0, Math.Floor(value + 0.5)));

        internal static LandfillMaterialAmounts ForTemplate(int template, int choices, float area)
        {
            if (!LandfillConversionState.IsTemplate(template) || !LandfillConversionState.AreChoicesValid(choices) ||
                area <= 0 || float.IsNaN(area) || float.IsInfinity(area)) return default;
            int layout = choices & 15, ground = (choices >> 4) & 15;
            int access = (choices >> 12) & 15, perimeter = (choices >> 16) & 15;
            bool meadow = template == LandfillConversionState.Meadow;
            double accessShare = meadow ? (layout == 0 ? .08 : layout == 1 ? .12 : .06)
                : (layout == 0 ? .10 : layout == 1 ? .14 : .18);
            double extraAccess = access == 0 ? 0 : access == 1 ? .03 : .06;
            double planting = perimeter == 0 ? 0 : perimeter == 1 ? .008 : .016;
            double aggregateArea = area * (accessShare + extraAccess + (!meadow && ground == 2 ? .18 : 0));
            double depth = meadow ? (ground == 0 ? .10 : ground == 1 ? .06 : .08)
                : (ground == 0 ? .07 : ground == 1 ? .05 : .04);
            return new LandfillMaterialAmounts
            {
                Topsoil = Quantity((area - aggregateArea) * depth + area * planting),
                Aggregate = Quantity(aggregateArea * (meadow ? .08 : .12)),
                Panels = meadow ? 0 : Quantity(area * ((layout == 0 ? .42 : layout == 1 ? .35 : .31)
                    - extraAccess - planting * 2) / 2)
            };
        }

        internal static LandfillMaterialAmounts ForDemolition(float area) => new LandfillMaterialAmounts
        {
            Topsoil = Quantity(area * .01),
            Aggregate = Quantity(area * .02)
        };

        internal LandfillMaterialAmounts Recoverable() => new LandfillMaterialAmounts
        {
            Topsoil = Topsoil / 2,
            Aggregate = (int)((long)Aggregate * 60 / 100),
            Panels = (int)((long)Panels * 75 / 100)
        };

        internal bool Empty => Topsoil == 0 && Aggregate == 0 && Panels == 0;

        internal LandfillMaterialAmounts Scale(int numerator, int denominator) => new LandfillMaterialAmounts
        {
            Topsoil = (int)((long)Topsoil * numerator / denominator),
            Aggregate = (int)((long)Aggregate * numerator / denominator),
            Panels = (int)((long)Panels * numerator / denominator)
        };

        public static LandfillMaterialAmounts operator +(LandfillMaterialAmounts a, LandfillMaterialAmounts b) =>
            new LandfillMaterialAmounts
            {
                Topsoil = (int)Math.Min(int.MaxValue, (long)a.Topsoil + b.Topsoil),
                Aggregate = (int)Math.Min(int.MaxValue, (long)a.Aggregate + b.Aggregate),
                Panels = (int)Math.Min(int.MaxValue, (long)a.Panels + b.Panels)
            };

        public static LandfillMaterialAmounts operator -(LandfillMaterialAmounts a, LandfillMaterialAmounts b) =>
            new LandfillMaterialAmounts
            {
                Topsoil = Math.Max(0, a.Topsoil - b.Topsoil),
                Aggregate = Math.Max(0, a.Aggregate - b.Aggregate),
                Panels = Math.Max(0, a.Panels - b.Panels)
            };

        internal void Write<T>(ref T writer) where T : IWriter
        {
            writer.Write(Topsoil);
            writer.Write(Aggregate);
            writer.Write(Panels);
        }

        internal void Read<T>(ref T reader) where T : IReader
        {
            reader.Read(out Topsoil);
            reader.Read(out Aggregate);
            reader.Read(out Panels);
            Topsoil = Math.Max(0, Topsoil);
            Aggregate = Math.Max(0, Aggregate);
            Panels = Math.Max(0, Panels);
        }

        internal string ToPayload() => $"[{Topsoil},{Aggregate},{Panels}]";
    }

    // Amounts belong to one landfill. Stock is available for its next conversion.
    // Installed amounts represent the conversion and can only return to stock through recovery.
    public struct LandfillMaterialInventory : IComponentData, ISerializable
    {
        internal LandfillMaterialAmounts Stock;
        internal LandfillMaterialAmounts Installed;
        internal LandfillMaterialAmounts DeliveryTarget;

        public void Serialize<T>(T writer) where T : IWriter
        {
            Stock.Write(ref writer);
            Installed.Write(ref writer);
            DeliveryTarget.Write(ref writer);
        }

        public void Deserialize<T>(T reader) where T : IReader
        {
            Stock.Read(ref reader);
            Installed.Read(ref reader);
            DeliveryTarget.Read(ref reader);
        }
    }
}
