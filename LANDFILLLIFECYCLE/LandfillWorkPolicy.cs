using System;
using Colossal.Serialization.Entities;
using Game.City;
using Unity.Entities;

namespace LANDFILLLIFECYCLE
{
    public struct LandfillWorkPolicy : IComponentData, ISerializable
    {
        private int m_InputsPlusOne, m_TimeScale, m_ChangeInputsPlusOne, m_ChangeTimeScale;
        internal LifecycleInputLevel Inputs => ReadInputs(m_InputsPlusOne);
        internal LifecycleInputLevel ChangeInputs => ReadInputs(m_ChangeInputsPlusOne);
        internal int TimeScale => ReadTimeScale(m_TimeScale);
        internal int ChangeTimeScale => ReadTimeScale(m_ChangeTimeScale);

        internal static LifecycleInputLevel CurrentInputs => Mod.CurrentSettings?.RequiredInputs ?? LifecycleInputLevel.Balanced;
        internal static int CurrentTimeScale => Mod.CurrentSettings?.RequiredTime switch
        {
            LifecycleTimeLevel.Balanced => 3,
            LifecycleTimeLevel.Realistic => 10,
            _ => 1
        };

        private static LifecycleInputLevel ReadInputs(int stored) => stored >= 1 && stored <= 5
            ? (LifecycleInputLevel)(stored - 1) : LifecycleInputLevel.Balanced;
        private static int ReadTimeScale(int stored) => stored == 3 || stored == 10 ? stored : 1;
        internal static int MaterialPercent(LifecycleInputLevel inputs) => inputs switch
        {
            LifecycleInputLevel.None or LifecycleInputLevel.Financial => 0,
            LifecycleInputLevel.Low => 50,
            LifecycleInputLevel.Realistic => 150,
            _ => 100
        };

        internal static LandfillWorkPolicy Read(EntityManager manager, Entity landfill) =>
            manager.HasComponent<LandfillWorkPolicy>(landfill) ? manager.GetComponentData<LandfillWorkPolicy>(landfill) : default;

        internal void Store(EntityManager manager, Entity landfill)
        {
            if (manager.HasComponent<LandfillWorkPolicy>(landfill)) manager.SetComponentData(landfill, this);
            else manager.AddComponentData(landfill, this);
        }

        internal void CaptureConversion(LifecycleInputLevel inputs, int timeScale)
        {
            m_InputsPlusOne = (int)inputs + 1;
            m_TimeScale = timeScale;
        }

        internal void CaptureChange()
        {
            m_ChangeInputsPlusOne = (int)CurrentInputs + 1;
            m_ChangeTimeScale = CurrentTimeScale;
        }

        internal static int Fee(double area, int perSquareMetre) =>
            (int)Math.Min(PlayerMoney.kMaxMoney, Math.Ceiling(Math.Max(0, area) * perSquareMetre));

        internal static bool CanPay(EntityManager manager, Entity city, int fee) => fee == 0 ||
            (city != Entity.Null && manager.Exists(city) && manager.HasComponent<PlayerMoney>(city) &&
                manager.GetComponentData<PlayerMoney>(city).money >= fee);

        internal static void Pay(EntityManager manager, Entity city, int fee)
        {
            if (fee == 0) return;
            var funds = manager.GetComponentData<PlayerMoney>(city);
            if (funds.m_Unlimited) return;
            funds.Subtract(fee);
            manager.SetComponentData(city, funds);
        }

        internal static bool Refund(EntityManager manager, Entity city, int fee)
        {
            if (city == Entity.Null || !manager.Exists(city) || !manager.HasComponent<PlayerMoney>(city)) return false;
            var funds = manager.GetComponentData<PlayerMoney>(city);
            if (!funds.m_Unlimited)
            {
                funds = new PlayerMoney((int)Math.Min(PlayerMoney.kMaxMoney, (long)funds.money + fee));
                manager.SetComponentData(city, funds);
            }
            return true;
        }

        public void Serialize<T>(T writer) where T : IWriter
        {
            writer.Write(m_InputsPlusOne);
            writer.Write(m_TimeScale);
            writer.Write(m_ChangeInputsPlusOne);
            writer.Write(m_ChangeTimeScale);
        }

        public void Deserialize<T>(T reader) where T : IReader
        {
            reader.Read(out m_InputsPlusOne);
            reader.Read(out m_TimeScale);
            reader.Read(out m_ChangeInputsPlusOne);
            reader.Read(out m_ChangeTimeScale);
        }
    }
}
