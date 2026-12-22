using System;
using System.Collections.Generic;
using Colossal.Serialization.Entities;
using Game;
using Game.Common;
using Game.SceneFlow;
using Game.Simulation;
using Unity.Collections;
using Unity.Entities;

namespace LANDFILLLIFECYCLE
{
    internal enum ConversionStep { WaitingForMaterials = 1, ReceivingMaterials, Building, Converted }

    public struct LandfillConversionWork : IComponentData, ISerializable
    {
        internal const int TicksPerSecond = (int)CoverStageClock.TicksPerSecond;
        internal const int FirstDelivery = 3 * TicksPerSecond;
        internal const int DeliveryDuration = 8 * TicksPerSecond;
        internal const int BuildDuration = 40 * TicksPerSecond;
        internal const int AbortDeadline = DeliveryDuration + 20 * TicksPerSecond;
        internal const int TotalDuration = DeliveryDuration + BuildDuration;

        internal float Area;
        internal int Elapsed;
        internal bool Paused;

        internal ConversionStep Step => Elapsed < FirstDelivery ? ConversionStep.WaitingForMaterials :
            Elapsed < DeliveryDuration ? ConversionStep.ReceivingMaterials :
            Elapsed < TotalDuration ? ConversionStep.Building : ConversionStep.Converted;
        internal bool CanAbort => Elapsed < AbortDeadline;
        internal static int DeliveryPercent(int elapsed) => elapsed < FirstDelivery ? 0 : elapsed >= DeliveryDuration ? 100 :
            Math.Max(1, (elapsed - FirstDelivery) * 100 / (DeliveryDuration - FirstDelivery));
        internal int DeliveredPercent => DeliveryPercent(Elapsed);
        internal int BuildRemaining => Math.Min(BuildDuration, Math.Max(0, TotalDuration - Elapsed));

        internal bool Advance()
        {
            if (Paused || Elapsed >= TotalDuration) return false;
            Elapsed++;
            return true;
        }

        public void Serialize<T>(T writer) where T : IWriter
        {
            writer.Write(Area);
            writer.Write(Elapsed);
            writer.Write(Paused ? 1 : 0);
        }

        public void Deserialize<T>(T reader) where T : IReader
        {
            reader.Read(out Area);
            reader.Read(out Elapsed);
            reader.Read(out int paused);
            Elapsed = Math.Max(0, Math.Min(TotalDuration, Elapsed));
            Paused = Elapsed < TotalDuration && paused == 1;
        }
    }

    public partial class LandfillConversionSystem : GameSystemBase
    {
        private EntityQuery m_Work;
        private SimulationSystem m_Simulation;
        private LandfillClosureSystem m_Closure;
        private readonly HashSet<Entity> m_DeliveryWarnings = new HashSet<Entity>();

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            m_Closure = World.GetOrCreateSystemManaged<LandfillClosureSystem>();
            m_Work = GetEntityQuery(ComponentType.ReadWrite<LandfillConversionWork>(),
                ComponentType.ReadOnly<LandfillClosureState>(), ComponentType.Exclude<Deleted>());
            RequireForUpdate(m_Work);
        }

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            m_DeliveryWarnings.Clear();
        }

        protected override void OnUpdate()
        {
            if (GameManager.instance == null || GameManager.instance.gameMode != GameMode.Game ||
                GameManager.instance.isGameLoading || m_Simulation.selectedSpeed <= 0) return;

            using var landfills = m_Work.ToEntityArray(Allocator.Temp);
            foreach (Entity landfill in landfills)
            {
                if (EntityManager.GetComponentData<LandfillClosureState>(landfill).m_Phase != LandfillLifecyclePhase.Closed)
                    continue;
                var work = EntityManager.GetComponentData<LandfillConversionWork>(landfill);
                if (!EntityManager.HasComponent<LandfillConversionState>(landfill)) continue;
                var plan = EntityManager.GetComponentData<LandfillConversionState>(landfill);
                if (work.Step == ConversionStep.Converted)
                {
                    AdvanceCompletedConversion(landfill, work, plan);
                    continue;
                }
                bool awaitingDelivery = work.Elapsed < LandfillConversionWork.DeliveryDuration &&
                    !InventoryFor(landfill, work, plan).DeliveryTarget.Empty;
                if (awaitingDelivery && m_Closure.GetInactiveReason(landfill) != LandfillInactiveReason.None)
                {
                    if (!work.Paused && m_DeliveryWarnings.Add(landfill))
                    {
                        World.GetExistingSystemManaged<LandfillLifecycleUISystem>()?.Notify(landfill, LandfillNotice.DeliveryBlocked);
                        Mod.log.Info($"CONVERSION DELIVERY BLOCKED facility={landfill}");
                    }
                    continue;
                }
                if (m_DeliveryWarnings.Remove(landfill))
                    Mod.log.Info($"CONVERSION DELIVERY RESUMED facility={landfill}");
                if (m_Simulation.frameIndex % LandfillWorkPolicy.Read(EntityManager, landfill).TimeScale != 0) continue;
                var before = work;
                if (!work.Advance()) continue;
                AdvanceConversionMaterials(landfill, before, work, plan);
                EntityManager.SetComponentData(landfill, work);
                switch (work.Elapsed)
                {
                    case LandfillConversionWork.FirstDelivery:
                        LogTransition(landfill, work.Elapsed, "FIRST MATERIALS");
                        SendNotice(landfill, LandfillNotice.ConversionStarted);
                        break;
                    case LandfillConversionWork.DeliveryDuration:
                        LogTransition(landfill, work.Elapsed, "BUILD TIMER STARTED");
                        break;
                    case LandfillConversionWork.AbortDeadline:
                        LogTransition(landfill, work.Elapsed, "ABORT WINDOW EXPIRED");
                        break;
                    case LandfillConversionWork.TotalDuration:
                        LogTransition(landfill, work.Elapsed, "COMPLETE");
                        SendNotice(landfill, LandfillNotice.ConversionComplete);
                        break;
                }
            }
        }

        internal bool IsDeliveryBlocked(Entity landfill) => m_DeliveryWarnings.Contains(landfill);

        private void SendNotice(Entity landfill, LandfillNotice notice) =>
            World.GetExistingSystemManaged<LandfillLifecycleUISystem>()?.Notify(landfill, notice);

        private void LogTransition(Entity landfill, int elapsed, string transition) =>
            Mod.log.Info($"CONVERSION {transition} facility={landfill} elapsedTicks={elapsed} " +
                $"frame={m_Simulation.frameIndex} speed={m_Simulation.selectedSpeed}");
    }
}
