using Colossal.Serialization.Entities;
using Unity.Entities;

namespace LANDFILLLIFECYCLE
{
    public struct LandfillConversionState : IComponentData, ISerializable
    {
        internal const int CurrentVersion = 1;
        internal const int Meadow = 1;
        internal const int Solar = 2;

        internal int Version;
        internal int Selected;
        internal int PlanChoices;
        internal int MeadowDraft;
        internal int SolarDraft;

        internal static bool IsTemplate(int template) => template == Meadow || template == Solar;

        // One four-bit field per category. The option order stays stable across releases.
        internal static bool AreChoicesValid(int choices) =>
            choices >= 0 && choices <= 0x22222 &&
            (choices & 15) <= 2 && ((choices >> 4) & 15) <= 2 && ((choices >> 8) & 15) <= 2 &&
            ((choices >> 12) & 15) <= 2 && ((choices >> 16) & 15) <= 2;

        internal bool IsSupported => Version == CurrentVersion &&
            (Selected == 0 || IsTemplate(Selected)) &&
            AreChoicesValid(PlanChoices) && AreChoicesValid(MeadowDraft) && AreChoicesValid(SolarDraft);

        internal void SaveDraft(int template, int choices)
        {
            if (template == Meadow) MeadowDraft = choices;
            else SolarDraft = choices;
            if (Selected == template) PlanChoices = choices;
        }

        internal void Select(int template)
        {
            Selected = template;
            PlanChoices = template == Meadow ? MeadowDraft : SolarDraft;
            if (template == Meadow) SolarDraft = 0;
            else MeadowDraft = 0;
        }

        public void Serialize<T>(T writer) where T : IWriter
        {
            writer.Write(Version);
            writer.Write(Selected);
            writer.Write(PlanChoices);
            writer.Write(MeadowDraft);
            writer.Write(SolarDraft);
        }

        public void Deserialize<T>(T reader) where T : IReader
        {
            reader.Read(out Version);
            reader.Read(out Selected);
            reader.Read(out PlanChoices);
            reader.Read(out MeadowDraft);
            reader.Read(out SolarDraft);
        }
    }
}
