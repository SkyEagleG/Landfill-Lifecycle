using Colossal.Serialization.Entities;
using Unity.Entities;

namespace LANDFILLLIFECYCLE
{
    // Operating is represented by the absence of this component.
    // Capping and Closed are DEVELOPMENT-ONLY labels in V5.4.
    // They do not stop garbage processing or trucks.
    public enum LandfillLifecyclePhase : int
    {
        Operating = 0,
        Capping = 1,
        Closed = 2
    }

    public struct LandfillClosureState : IComponentData, ISerializable
    {
        public int m_Version;
        public LandfillLifecyclePhase m_Phase;

        public void Serialize<TWriter>(TWriter writer) where TWriter : IWriter
        {
            writer.Write(m_Version);
            writer.Write((int)m_Phase);
        }

        public void Deserialize<TReader>(TReader reader) where TReader : IReader
        {
            reader.Read(out m_Version);
            int phase;
            reader.Read(out phase);
            m_Phase = phase == 1 ? LandfillLifecyclePhase.Capping :
                phase == 2 ? LandfillLifecyclePhase.Closed : LandfillLifecyclePhase.Operating;
        }
    }
}
