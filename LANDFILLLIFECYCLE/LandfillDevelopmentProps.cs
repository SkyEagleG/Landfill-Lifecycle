using Colossal.Serialization.Entities;
using Colossal.UI.Binding;
using Game;
using Game.Areas;
using Game.Common;
using Game.SceneFlow;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;

namespace LANDFILLLIFECYCLE
{
    internal enum BasicPropMode { Normal, Remove, Allow }
    internal enum PlaceholderMode { Normal, Hide, Show, Delete }
    internal enum PropTestAction { RemoveBasic = 1, AllowBasic, HidePlaceholders, ShowPlaceholders }

    public struct LandfillDevelopmentPropState : IComponentData, ISerializable
    {
        internal Entity Lot;
        internal BasicPropMode Basic;
        internal PlaceholderMode Placeholders;

        public void Serialize<T>(T writer) where T : IWriter
        {
            writer.Write(Lot);
            writer.Write((int)Basic);
            writer.Write((int)Placeholders);
        }

        public void Deserialize<T>(T reader) where T : IReader
        {
            reader.Read(out Lot);
            reader.Read(out int basic);
            reader.Read(out int placeholders);
            Basic = basic == 1 || basic == 2 ? (BasicPropMode)basic : BasicPropMode.Normal;
            Placeholders = placeholders == 1 || placeholders == 2 ? (PlaceholderMode)placeholders : PlaceholderMode.Normal;
        }
    }

    public struct LandfillHiddenPlaceholder : IComponentData, IEmptySerializable { }

    public partial class LandfillWastePropSystem
    {
        private bool ResolveLotOwner(Entity lot, out Entity facility)
        {
            facility = Entity.Null;
            if (!Live(lot) || !EM.HasComponent<Owner>(lot)) return false;
            facility = EM.GetComponentData<Owner>(lot).m_Owner;
            return Live(facility) && SupportedLot(facility, lot);
        }

        private bool IsCappingLot(Entity facility, Entity lot) => ActiveCapping(facility) &&
            EM.HasComponent<LandfillWastePropSuppression>(facility) &&
            EM.GetComponentData<LandfillWastePropSuppression>(facility).Lot == lot;

        private bool TryGetDevelopmentState(Entity facility, Entity lot, out LandfillDevelopmentPropState state)
        {
            state = default;
            if (!EM.HasComponent<LandfillDevelopmentPropState>(facility)) return false;
            state = EM.GetComponentData<LandfillDevelopmentPropState>(facility);
            return state.Lot == lot;
        }

        internal Entity ManagedLot(Entity facility)
        {
            if (EM.HasComponent<LandfillDevelopmentPropState>(facility))
                return EM.GetComponentData<LandfillDevelopmentPropState>(facility).Lot;
            return EM.HasComponent<LandfillWastePropSuppression>(facility)
                ? EM.GetComponentData<LandfillWastePropSuppression>(facility).Lot : Entity.Null;
        }

        internal bool GetSweepModes(Entity lot, bool autoCleanup, out bool removeBasic, out PlaceholderMode placeholders)
        {
            removeBasic = false;
            placeholders = PlaceholderMode.Normal;
            if (!ResolveLotOwner(lot, out Entity facility)) return false;
            if (TryGetDevelopmentState(facility, lot, out var state))
            {
                removeBasic = state.Basic == BasicPropMode.Remove;
                placeholders = state.Placeholders;
            }
            if (placeholders == PlaceholderMode.Normal && IsCappingLot(facility, lot))
            {
                if (EM.HasComponent<LandfillCappingPropChoice>(facility))
                    placeholders = EM.GetComponentData<LandfillCappingPropChoice>(facility).RemovePlaceholders
                        ? PlaceholderMode.Delete : PlaceholderMode.Normal;
                else if (autoCleanup)
                    placeholders = PlaceholderMode.Delete;
            }
            return removeBasic || placeholders != PlaceholderMode.Normal;
        }

        internal bool NeedsRelocationGuard(Entity lot) => IsSuppressedLot(lot) ||
            GetSweepModes(lot, Mod.CurrentSettings?.RemoveMissingLandfillPlaceholders == true, out _, out _);

        internal string ApplyDevelopmentAction(Entity facility, PropTestAction action)
        {
            if (!InGame || !Live(facility) || !EM.HasBuffer<SubArea>(facility)) return "Select a supported vanilla landfill.";
            Entity lot = Entity.Null;
            foreach (var area in EM.GetBuffer<SubArea>(facility, true))
            {
                if (!EM.HasComponent<Storage>(area.m_Area)) continue;
                if (!ResolveLotOwner(area.m_Area, out Entity owner) || owner != facility ||
                    (lot != Entity.Null && lot != area.m_Area))
                    return "The landfill must own one verified vanilla garbage lot.";
                lot = area.m_Area;
            }
            if (lot == Entity.Null) return "No supported garbage lot was found.";
            bool removing = action == PropTestAction.RemoveBasic || action == PropTestAction.HidePlaceholders;
            var closure = World.GetExistingSystemManaged<LandfillClosureSystem>();
            if (removing && !ActiveCapping(facility) &&
                (!closure.TryReadStorage(facility, out long waste, out long cap) || waste < cap))
                return "Prop removal requires a full landfill or an active capping or closure plan.";

            if (!TryGetDevelopmentState(facility, lot, out var state)) state = new LandfillDevelopmentPropState { Lot = lot };
            string result;
            switch (action)
            {
                case PropTestAction.RemoveBasic:
                    state.Basic = BasicPropMode.Remove;
                    result = "Stock prop removal and respawn blocking started.";
                    break;
                case PropTestAction.AllowBasic:
                    state.Basic = BasicPropMode.Allow;
                    result = "The native generator can place stock props again as the lot fills.";
                    break;
                case PropTestAction.HidePlaceholders:
                    state.Placeholders = PlaceholderMode.Hide;
                    result = "Verified missing placeholders will be hidden and can be shown again.";
                    break;
                case PropTestAction.ShowPlaceholders:
                    state.Placeholders = PlaceholderMode.Show;
                    result = "Placeholders hidden by the Development control will be shown again.";
                    break;
                default:
                    return "";
            }
            if (EM.HasComponent<LandfillDevelopmentPropState>(facility))
                EM.SetComponentData(facility, state);
            else
                EM.AddComponentData(facility, state);
            return result;
        }
    }

    public partial class LandfillLifecycleUISystem
    {
        private ValueBinding<string> m_DevPropResult;

        private bool DevelopmentPropsAvailable => Mod.CurrentSettings?.ShowDevelopmentTab == true &&
            Mod.CurrentSettings.EnableDevelopmentStateReset &&
            !m_Surface.MaintenanceLocksWork && GameManager.instance?.gameMode == GameMode.Game &&
            !GameManager.instance.isGameLoading;

        private void RegisterDevelopmentPropBindings()
        {
            AddBinding(m_DevPropResult = new ValueBinding<string>(Group, "developmentPropResult", ""));
            AddBinding(new TriggerBinding(Group, "fillLandfillForDevelopment", () =>
                m_DevPropResult.Update(FillLandfillForDevelopment(GetSelected()))));
            AddBinding(new TriggerBinding<int>(Group, "developmentProps", command =>
            {
                if (!DevelopmentPropsAvailable || command < 1 || command > 4) return;
                var system = World.GetExistingSystemManaged<LandfillWastePropSystem>();
                m_DevPropResult.Update(system.ApplyDevelopmentAction(GetSelected(), (PropTestAction)command));
            }));
        }
    }
}
