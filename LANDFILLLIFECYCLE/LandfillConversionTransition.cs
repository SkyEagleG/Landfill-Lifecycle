using System;
using Colossal.Serialization.Entities;
using Unity.Entities;

namespace LANDFILLLIFECYCLE
{
    internal enum ConversionTransitionKind { None, Redesign, Demolition }

    public struct LandfillConversionTransition : IComponentData, ISerializable
    {
        internal const int RedesignRemoval = 6 * LandfillConversionWork.TicksPerSecond;
        internal const int RedesignRebuild = 10 * LandfillConversionWork.TicksPerSecond;
        internal const int RezoningDuration = 120 * LandfillConversionWork.TicksPerSecond;
        internal const int DemolitionDuration = 12 * LandfillConversionWork.TicksPerSecond;

        internal int RedesignChoicesPlusOne;
        internal bool DemolitionEnabled;
        internal int Replacement;
        internal int ReplacementChoices;
        internal ConversionTransitionKind Kind;
        internal int Elapsed;
        internal LandfillMaterialAmounts DemolitionCost;
        internal LandfillMaterialAmounts DemolitionDeliveries;
        internal LandfillMaterialAmounts Recovery;
        internal LandfillMaterialAmounts ReplacementDeficit;

        internal bool Active => Kind != ConversionTransitionKind.None;
        internal int DemolitionProgress => Math.Max(0, Math.Min(DemolitionDuration, Elapsed - RezoningDuration));
        internal LandfillMaterialAmounts EarlyReplacement => ReplacementDeficit.Scale(1, 2);

        internal void SetDemolitionBudget(float area, LandfillMaterialInventory inventory, LifecycleInputLevel inputs)
        {
            int percent = LandfillWorkPolicy.MaterialPercent(inputs);
            DemolitionCost = LandfillMaterialAmounts.ForDemolition(area).Scale(percent, 100);
            DemolitionDeliveries = DemolitionCost - inventory.Stock;
            Recovery = inventory.Installed.Recoverable();
            var replacementCost = LandfillMaterialAmounts.ForTemplate(Replacement, ReplacementChoices, area).Scale(percent, 100);
            ReplacementDeficit = replacementCost - ((inventory.Stock - DemolitionCost) + Recovery);
        }

        public void Serialize<T>(T writer) where T : IWriter
        {
            writer.Write(RedesignChoicesPlusOne);
            writer.Write(DemolitionEnabled ? 1 : 0);
            writer.Write(Replacement);
            writer.Write(ReplacementChoices);
            writer.Write((int)Kind);
            writer.Write(Elapsed);
            DemolitionCost.Write(ref writer);
            DemolitionDeliveries.Write(ref writer);
            Recovery.Write(ref writer);
            ReplacementDeficit.Write(ref writer);
        }

        public void Deserialize<T>(T reader) where T : IReader
        {
            reader.Read(out RedesignChoicesPlusOne);
            reader.Read(out int enabled);
            reader.Read(out Replacement);
            reader.Read(out ReplacementChoices);
            reader.Read(out int kind);
            reader.Read(out Elapsed);
            DemolitionEnabled = enabled == 1;
            Kind = kind == 1 ? ConversionTransitionKind.Redesign :
                kind == 2 ? ConversionTransitionKind.Demolition : ConversionTransitionKind.None;
            int limit = Kind == ConversionTransitionKind.Redesign ? RedesignRemoval + RedesignRebuild
                : RezoningDuration + DemolitionDuration;
            Elapsed = Math.Max(0, Math.Min(limit - 1, Elapsed));
            DemolitionCost.Read(ref reader);
            DemolitionDeliveries.Read(ref reader);
            Recovery.Read(ref reader);
            ReplacementDeficit.Read(ref reader);
        }
    }

    public partial class LandfillConversionSystem
    {
        internal LandfillMaterialInventory InventoryFor(Entity facility, LandfillConversionWork work, LandfillConversionState plan)
        {
            if (EntityManager.HasComponent<LandfillMaterialInventory>(facility))
                return EntityManager.GetComponentData<LandfillMaterialInventory>(facility);
            // Earlier saves already record the template and timer. Reconstruct its prototype quantities once.
            var required = LandfillMaterialAmounts.ForTemplate(plan.Selected, plan.PlanChoices, work.Area);
            return work.Step == ConversionStep.Converted ? new LandfillMaterialInventory { Installed = required } :
                new LandfillMaterialInventory { DeliveryTarget = required, Stock = required.Scale(work.DeliveredPercent, 100) };
        }

        private void StoreInventory(Entity facility, LandfillMaterialInventory inventory)
        {
            if (EntityManager.HasComponent<LandfillMaterialInventory>(facility)) EntityManager.SetComponentData(facility, inventory);
            else EntityManager.AddComponentData(facility, inventory);
        }

        internal void BeginConversionWork(Entity facility, float area, LandfillConversionState plan, LifecycleInputLevel inputs, int timeScale)
        {
            var inventory = EntityManager.HasComponent<LandfillMaterialInventory>(facility)
                ? EntityManager.GetComponentData<LandfillMaterialInventory>(facility) : default;
            var policy = LandfillWorkPolicy.Read(EntityManager, facility);
            policy.CaptureConversion(inputs, timeScale);
            policy.Store(EntityManager, facility);
            var required = LandfillMaterialAmounts.ForTemplate(plan.Selected, plan.PlanChoices, area)
                .Scale(LandfillWorkPolicy.MaterialPercent(inputs), 100);
            inventory.DeliveryTarget = required - inventory.Stock;
            var work = new LandfillConversionWork { Area = area,
                Elapsed = inventory.DeliveryTarget.Empty ? LandfillConversionWork.DeliveryDuration : 0 };
            StoreInventory(facility, inventory);
            if (EntityManager.HasComponent<LandfillConversionWork>(facility)) EntityManager.SetComponentData(facility, work);
            else EntityManager.AddComponentData(facility, work);
            SendNotice(facility, work.Step == ConversionStep.WaitingForMaterials ?
                LandfillNotice.PreConversionStarted : LandfillNotice.ConversionStarted);
            Mod.log.Info($"CONVERSION SUPPLY START facility={facility} stock={inventory.Stock.ToPayload()} " +
                $"required={required.ToPayload()} stillNeeded={inventory.DeliveryTarget.ToPayload()}");
        }

        internal void CancelRezoningDeliveries(Entity facility, LandfillConversionWork work,
            LandfillConversionState plan, LandfillConversionTransition change)
        {
            var inventory = InventoryFor(facility, work, plan);
            inventory.Stock -= change.DemolitionDeliveries.Scale(
                LandfillConversionWork.DeliveryPercent(change.Elapsed), 100);
            StoreInventory(facility, inventory);
        }

        internal void ClearConversionWork(Entity facility)
        {
            m_DeliveryWarnings.Remove(facility);
            EntityManager.RemoveComponent<LandfillConversionWork>(facility);
            if (EntityManager.HasComponent<LandfillWorkPolicy>(facility))
                EntityManager.RemoveComponent<LandfillWorkPolicy>(facility);
            if (EntityManager.HasComponent<LandfillConversionTransition>(facility))
                EntityManager.RemoveComponent<LandfillConversionTransition>(facility);
            if (EntityManager.HasComponent<LandfillMaterialInventory>(facility))
            {
                var inventory = EntityManager.GetComponentData<LandfillMaterialInventory>(facility);
                inventory.Installed = inventory.DeliveryTarget = default;
                EntityManager.SetComponentData(facility, inventory);
            }
        }

        private void AdvanceConversionMaterials(Entity facility, LandfillConversionWork before, LandfillConversionWork after,
            LandfillConversionState plan)
        {
            if (after.DeliveredPercent == before.DeliveredPercent && after.Step != ConversionStep.Converted) return;
            var inventory = InventoryFor(facility, before, plan);
            inventory.Stock += inventory.DeliveryTarget.Scale(after.DeliveredPercent, 100) -
                inventory.DeliveryTarget.Scale(before.DeliveredPercent, 100);
            if (after.Step == ConversionStep.Converted)
            {
                var inputs = LandfillWorkPolicy.Read(EntityManager, facility).Inputs;
                var required = LandfillMaterialAmounts.ForTemplate(plan.Selected, plan.PlanChoices, after.Area)
                    .Scale(LandfillWorkPolicy.MaterialPercent(inputs), 100);
                inventory.Stock -= required;
                inventory.Installed = required;
                inventory.DeliveryTarget = default;
            }
            StoreInventory(facility, inventory);
        }

        private void AdvanceCompletedConversion(Entity facility, LandfillConversionWork work, LandfillConversionState plan)
        {
            if (!EntityManager.HasComponent<LandfillConversionTransition>(facility)) return;
            var change = EntityManager.GetComponentData<LandfillConversionTransition>(facility);
            if (!change.Active || m_Simulation.frameIndex % LandfillWorkPolicy.Read(EntityManager, facility).ChangeTimeScale != 0) return;
            int previous = change.Elapsed++;
            if (change.Kind == ConversionTransitionKind.Redesign)
            {
                AdvanceRedesign(facility, work, plan, change);
                return;
            }
            AdvanceDemolition(facility, work, plan, change, previous);
        }

        private void AdvanceRedesign(Entity facility, LandfillConversionWork work, LandfillConversionState plan,
            LandfillConversionTransition change)
        {
            if (change.Elapsed == LandfillConversionTransition.RedesignRemoval)
                LogTransition(facility, change.Elapsed, "REDESIGN EXISTING OPTIONS REMOVED; REBUILD STARTED");
            if (change.Elapsed >= LandfillConversionTransition.RedesignRemoval + LandfillConversionTransition.RedesignRebuild)
            {
                int previousChoices = plan.PlanChoices;
                plan.SaveDraft(plan.Selected, change.RedesignChoicesPlusOne - 1);
                var inventory = InventoryFor(facility, work, plan);
                var inputs = LandfillWorkPolicy.Read(EntityManager, facility).Inputs;
                inventory.Installed = LandfillMaterialAmounts.ForTemplate(plan.Selected, plan.PlanChoices, work.Area)
                    .Scale(LandfillWorkPolicy.MaterialPercent(inputs), 100);
                StoreInventory(facility, inventory);
                EntityManager.SetComponentData(facility, plan);
                LogTransition(facility, change.Elapsed,
                    $"REDESIGN COMPLETE previousChoices={previousChoices} choices={plan.PlanChoices}");
                SendNotice(facility, LandfillNotice.RedesignComplete);
                change.Kind = ConversionTransitionKind.None;
                change.Elapsed = change.RedesignChoicesPlusOne = 0;
            }
            EntityManager.SetComponentData(facility, change);
        }

        private void AdvanceDemolition(Entity facility, LandfillConversionWork work, LandfillConversionState plan,
            LandfillConversionTransition change, int previous)
        {
            var inventory = InventoryFor(facility, work, plan);
            int beforeDelivery = LandfillConversionWork.DeliveryPercent(previous);
            int afterDelivery = LandfillConversionWork.DeliveryPercent(change.Elapsed);
            if (afterDelivery != beforeDelivery)
                inventory.Stock += change.DemolitionDeliveries.Scale(afterDelivery, 100) -
                    change.DemolitionDeliveries.Scale(beforeDelivery, 100);
            if (change.Elapsed == LandfillConversionTransition.RezoningDuration)
            {
                inventory.Stock -= change.DemolitionCost;
                LogTransition(facility, change.Elapsed, "REZONING APPROVED");
                SendNotice(facility, LandfillNotice.DemolitionStarted);
            }
            int progress = change.DemolitionProgress;
            int duration = LandfillConversionTransition.DemolitionDuration;
            if (progress > 0)
            {
                var recovered = change.Recovery.Scale(progress, duration) - change.Recovery.Scale(progress - 1, duration);
                var delivered = change.EarlyReplacement.Scale(progress, duration) - change.EarlyReplacement.Scale(progress - 1, duration);
                inventory.Stock += recovered + delivered;
            }
            if (progress == duration)
            {
                inventory.Installed = default;
                StoreInventory(facility, inventory);
                plan.SaveDraft(change.Replacement, change.ReplacementChoices);
                plan.Select(change.Replacement);
                EntityManager.SetComponentData(facility, plan);
                EntityManager.RemoveComponent<LandfillConversionTransition>(facility);
                var policy = LandfillWorkPolicy.Read(EntityManager, facility);
                SendNotice(facility, LandfillNotice.DemolitionComplete);
                BeginConversionWork(facility, work.Area, plan, policy.ChangeInputs, policy.ChangeTimeScale);
                LogTransition(facility, change.Elapsed, "DEMOLITION COMPLETE; REPLACEMENT STARTED");
            }
            else
            {
                StoreInventory(facility, inventory);
                EntityManager.SetComponentData(facility, change);
            }
        }
    }
}

